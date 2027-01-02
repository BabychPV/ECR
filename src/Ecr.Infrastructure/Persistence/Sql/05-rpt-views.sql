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

-- src/Ecr.Infrastructure/Persistence/Sql/05-rpt-views.sql
-- ✎ P-1124-3 (D-609, людина 24.11): вʼюху зрізу `rpt.v_WaterReport_v1` і таблиці зрізів (`rpt.ReportDef`, `ReportVersion`,
-- `ReportSnapshot`, `ReportRow`) прибрано міграцією P1124RemoveReportSnapshots: звіти SSRS будуються лише із сирого шару нижче.

-- ══ B138 / B146 (D-536): позначка «перераховано після подання» для вʼюх сирих даних ════════
-- Рішення людини 16.11 («додай позначку у в'юхи»). ЄДИНЕ визначення правила в SQL: стани аркушів (wf.ApprovalState:
-- документ × аркуш × копія × період), які ПОДАНІ (Status = 1) і для яких у журналі є запис перерахунку
-- `SheetRecalc / RecalculatedAfterSubmission`, пізніший за подання (SubmittedAt). Те саме правило, що в картці документа
-- і черзі «До погодження» (RecalculatedAfterSubmissionMark, B79; ключ журналу - RecalculationSkips.AuditCorrelation:
-- `sheet-recalc:{документ}:{аркуш}[#{копія}]:{період}`); звіряє їх тест ReportViewRecalculatedAfterSubmissionTests.
-- Повторне подання зсуває SubmittedAt, затвердження знімає стан Submitted - позначка зникає без окремого запису.
-- ⚠ `rc.EntityId = a.SheetDefId` - надлишкова за змістом умова (аркуш уже є в ключі, записувач RecalculationJob кладе його
-- в EntityId). Журнал читається лише гарячий (aud.*), як і в картці.
-- ⛔ B146 (D-536): пошук - ОДИН seek на стан за IX_StructureChange_Recalc (EntityType, Operation, CorrelationId, ChangedAt;
-- 11-audit-tables.sql), FORCESEEK. Заміри 16.11 (згенерований обсяг, 200 станів, 500 000 рядків вʼюхи): без індексу на 150 000
-- записів журналу - скан усього журналу (3 104 читання), на 1 000 000 - seek по аркушу з key lookup на кожен запис
-- (+15,4 млн читань); з індексом без підказки - hash-зʼєднання з усіма записами операції (1 007 / 6 903 читання, росте з
-- журналом); з індексом і FORCESEEK - 200 seek-ів, ~1 150 читань незалежно від журналу. Сторож плану й межі - тест обсягу.
-- FORCESEEK без імені індексу дає той самий hash, що й без підказки (заміряно), тому індекс названо. ⚠ Наслідок: без індексу
-- (часткове оновлення, DBA видалив чи перейменував) читання вʼюх rpt падає Msg 308. Індекс створюють 11/12, які в setup-dev-db і
-- deploy-ecr йдуть ДО цього файла; сторож AuditStructureChangeEntityIndexTests звіряє ім'я з підказки з індексом у розгорнутій базі.
-- Вʼюхи приєднують функцію за ключем стану (`ras.ApprovalStateId = a.Id`): позначка рахується на СТАН аркуша, а не на
-- рядок вʼюхи. ⛔ Це єдине місце файла, де статус подання порівнюється (сторож StatusNumberingTests): вʼюхи за статусом
-- не фільтрують. Marked - tinyint 1: колонка вʼюхи `ISNULL(ras.Marked, 0)` виходить tinyint NOT NULL (CAST у вʼюсі дав би
-- nullable-колонку), а 0 - жива гілка «не позначено», не запасне значення.
CREATE OR ALTER FUNCTION rpt.fn_RecalculatedAfterSubmission ()
RETURNS TABLE
AS
RETURN
SELECT a.Id AS ApprovalStateId, CAST(1 AS tinyint) AS Marked
  FROM wf.ApprovalState AS a
 WHERE a.Status = 1
   AND EXISTS (SELECT 1
                 FROM aud.StructureChange AS rc WITH (FORCESEEK (IX_StructureChange_Recalc (EntityType, Operation, CorrelationId)))
                WHERE rc.EntityType = N'SheetRecalc' AND rc.EntityId = a.SheetDefId
                  AND rc.ChangedAt > a.SubmittedAt
                  AND rc.Operation = N'RecalculatedAfterSubmission'
                  AND rc.CorrelationId = CONCAT(N'sheet-recalc:', CAST(a.DocumentId AS nvarchar(20)), N':',
                          CAST(a.SheetDefId AS nvarchar(12)),
                          CASE WHEN a.SheetCopyId IS NULL THEN N'' ELSE CONCAT(N'#', CAST(a.SheetCopyId AS nvarchar(20))) END,
                          N':', CAST(a.PeriodKey AS nvarchar(10))));
GO

-- area-f-owner-month-once: does another month own the value of this cell? In a year layout (cfg.TemplateVersion.Layout = 1, table "months in
-- columns" or "one per period", monthly project, original of the sheet) a value, typed or computed, belongs to the month of its column, or to
-- the first month of the year if the column has none; what lies in the other months stays stored, but no page shows it. The same rule:
-- MonthColumnRouter in C# and @owner in the two procedures below. A month the project does not have owns nothing.
-- A view asks only for a cell that is not in the month of its column: NOT (year layout AND other month AND EXISTS (this)). With the months of
-- the projects joined to every cell the server read them again for each one: 87 thousand pages instead of 5.
CREATE OR ALTER FUNCTION rpt.fn_OtherMonthOwns (
    @LayoutKind tinyint, @PeriodKind tinyint, @SheetCopyId bigint, @ProjectId int, @PeriodKey int, @IsMonthColumn bit, @MonthNumber tinyint)
RETURNS TABLE
AS
RETURN
SELECT o.PeriodKey
  FROM doc.Period AS o
 WHERE @LayoutKind IN (0, 3) AND @PeriodKind = 0 AND @SheetCopyId IS NULL
   AND o.ProjectId = @ProjectId
   AND o.PeriodKey >= (@PeriodKey / 100) * 100 + CASE WHEN @IsMonthColumn = 1 THEN @MonthNumber ELSE 1 END
   AND o.PeriodKey <= CASE WHEN @IsMonthColumn = 1 THEN (@PeriodKey / 100) * 100 + @MonthNumber ELSE @PeriodKey - 1 END;
GO

-- F308: where the parts of a divided number belong: the period whose row keeps the number. The one rule for a move of the template, for the parts that go
-- with a number, and for "Where used" (live and archived). The parts of a month column lie under the month of the column, whatever periods the project has:
-- their period is the one with the days of that month (the year, the quarter; in a project of months the month itself). F05: a number that a year layout keeps
-- once lies in the first month of the year, and its parts under the month of its row. All others lie under the period itself, as does what has no period.
-- IsShared: not months, a month column: every period has a number of its own there, and the same parts divide them all. Always one row.
CREATE OR ALTER FUNCTION rpt.fn_PeriodOfParts (@PartKey int, @DocumentId bigint, @SheetCopyId bigint, @ColumnDefId int)
RETURNS TABLE
AS
RETURN
SELECT ISNULL(MIN(ISNULL(o.PeriodKey, @PartKey)), @PartKey) AS PeriodKey, -- no NULL in MIN: it would put a warning into the log of every start
       CAST(ISNULL(MAX(CASE WHEN p.PeriodKind <> 0 AND c.MonthNumber IS NOT NULL THEN 1 ELSE 0 END), 0) AS bit) AS IsShared
  FROM doc.Document        AS d
  JOIN doc.Project         AS p ON p.Id = d.ProjectId
  JOIN cfg.ColumnDef       AS c ON c.Id = @ColumnDefId
  JOIN cfg.TableDef        AS t ON t.Id = c.TableDefId
  JOIN cfg.SheetDef        AS s ON s.Id = t.SheetDefId
  JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
 CROSS APPLY (SELECT DATEFROMPARTS(@PartKey / 100, CASE WHEN @PartKey % 100 BETWEEN 1 AND 12 THEN @PartKey % 100 ELSE 1 END, 1) AS FirstDay) AS m
  LEFT JOIN doc.Period     AS o
    ON o.ProjectId = p.Id
   AND (   (c.MonthNumber IS NOT NULL AND @PartKey % 100 BETWEEN 1 AND 12 AND o.PeriodStart <= EOMONTH(m.FirstDay) AND o.PeriodEnd >= m.FirstDay)
        OR (c.MonthNumber IS NULL AND p.PeriodKind = 0 AND v.Layout = 1 AND t.LayoutKind = 3 AND @SheetCopyId IS NULL
            AND o.PeriodKey BETWEEN @PartKey / 100 * 100 AND @PartKey / 100 * 100 + 99))
 WHERE d.Id = @DocumentId;
GO

-- F308: the parts of archived numbers. A transfer takes the periods of the projects, so those of the later months of a year of quarters, or of one whole year,
-- stay in doc.*; while a year is given back some are in both places, there under a
-- new Id, and count once, as archived. Whether a number is archived its row says, not its parts.
CREATE OR ALTER FUNCTION rpt.fn_ArchivedParts ()
RETURNS TABLE
AS
RETURN
SELECT q.PeriodKey, q.Id, q.DocumentId, q.TableDefId, q.SheetCopyId, q.RowKey, q.ColumnDefId, q.PartNo, q.RegistryEntryId, q.DayFrom, q.DayTo, q.ValueNumeric
  FROM arc.CellPermitPart AS q
UNION ALL
SELECT q.PeriodKey, q.Id, q.DocumentId, q.TableDefId, q.SheetCopyId, q.RowKey, q.ColumnDefId, q.PartNo, q.RegistryEntryId, q.DayFrom, q.DayTo, q.ValueNumeric
  FROM doc.CellPermitPart AS q
 WHERE NOT EXISTS (SELECT 1 FROM arc.CellPermitPart AS a
                    WHERE a.PeriodKey = q.PeriodKey AND a.DocumentId = q.DocumentId AND a.TableDefId = q.TableDefId
                      AND (a.SheetCopyId = q.SheetCopyId OR (a.SheetCopyId IS NULL AND q.SheetCopyId IS NULL))
                      AND a.RowKey = q.RowKey AND a.ColumnDefId = q.ColumnDefId AND a.PartNo = q.PartNo);
GO


-- F75: the tables of year sheets (cfg.TemplateVersion.Layout = 1). The one place of the rule for the table views, their month-row views and the
-- data sets (17-rpt-datasets.sql). HasMonths - the table has month columns: "months in columns" (0), or "one per period" (3) with such columns.
-- ReadAs - the kind it is read as: 0 - its rows stand in every month with each value from the month that owns it (also a table with its months in
-- rows), so a sum over the year must take it once; 3 - one set of values, shown in the first month.
CREATE OR ALTER FUNCTION rpt.fn_YearTables ()
RETURNS TABLE
AS
RETURN
SELECT td.Id AS TableDefId, CAST(k.HasMonths AS bit) AS HasMonths,
       CAST(CASE WHEN k.HasMonths = 1
                      OR EXISTS (SELECT 1 FROM cfg.RowDef AS mr WHERE mr.TableDefId = td.Id AND mr.MonthNumber IS NOT NULL AND mr.IsDeleted = 0)
                 THEN 0 ELSE 3 END AS tinyint) AS ReadAs
  FROM cfg.TableDef AS td
  JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
  JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId AND tv.Layout = 1
 CROSS APPLY (SELECT CASE WHEN td.LayoutKind = 0
                               OR EXISTS (SELECT 1 FROM cfg.ColumnDef AS mc WHERE mc.TableDefId = td.Id AND mc.IsMonthColumn = 1 AND mc.IsDeleted = 0)
                          THEN 1 ELSE 0 END AS HasMonths) AS k
 WHERE td.LayoutKind IN (0, 3);
GO

-- F161: what a report may ask about a fixed row (cfg.RowDef): its name in every language it is written in, the row above it, its month, its kind.
-- The rules stand here once, for the table views of both generators and for the long views.
-- A total - a row with a number worked out from OTHER rows of the same table and period (cfg.FormulaDependency): added to them it counts twice.
-- A row worked out from its own cells only is none.
-- Joined as a set, one line a row (its key): a report that does not ask for the kind does not read it, one that expects many cells reads the formulas once.
-- Where the server expects few cells (new documents, old statistics) it asks for each cell instead. That must stay cheap: the formula of a row is
-- searched by IX_FormulaDef_Row, and EXISTS stops at the first other row it reads. Old statistics of the settings themselves are a third case: the
-- formulas and their dependencies are then read in full, once and not for each cell. Read to the end, with some hundreds of dependencies a total, such
-- a SELECT * took 16 minutes on 258 thousand cells. Not a function with a body: the server fills one for every report, also when nobody asks for the
-- kind. A database that already has one of that kind loses it first, CREATE OR ALTER cannot change the kind of a function.
IF OBJECT_ID(N'rpt.fn_TotalRows', N'TF') IS NOT NULL
    DROP FUNCTION rpt.fn_TotalRows;
GO
CREATE OR ALTER FUNCTION rpt.fn_TotalRows ()
RETURNS TABLE
AS
RETURN
SELECT o.Id AS RowDefId
  FROM cfg.RowDef AS o
 WHERE EXISTS (SELECT 1
                 FROM cfg.FormulaDef AS f
                 JOIN cfg.FormulaDependency AS dp ON dp.FormulaDefId = f.Id
                WHERE f.RowDefId = o.Id AND f.IsDeleted = 0 AND dp.SourceKind = 0 AND dp.DependsOnKind = 0 AND dp.TableDefId = o.TableDefId
                  AND COALESCE(dp.PeriodOffset, 0) = 0 AND (dp.RowKey <> o.RowKey OR (dp.RowKey IS NULL AND dp.FilterJson IS NOT NULL)));
GO

-- The month of a row without one of its own: that of the nearest row above it (RowMonths in C#). 90 steps: a recursion of more than 100 fails.
CREATE OR ALTER FUNCTION rpt.fn_MonthAbove (@RowDefId int)
RETURNS TABLE
AS
RETURN
WITH up AS (
    SELECT a.ParentRowDefId, a.MonthNumber, 1 AS Steps FROM cfg.RowDef AS a WHERE a.Id = @RowDefId AND a.IsDeleted = 0
    UNION ALL
    SELECT b.ParentRowDefId, b.MonthNumber, up.Steps + 1
      FROM up JOIN cfg.RowDef AS b ON b.Id = up.ParentRowDefId
     WHERE up.MonthNumber IS NULL AND b.IsDeleted = 0 AND up.Steps < 90)
SELECT MAX(up.MonthNumber) AS MonthNumber FROM up;
GO

-- The same for the rows under a row: its own month is read by its key, and only without one the rows above it are gone through. The recursion costs
-- some thirty pages a row, and nearly every row stands right under the row that has the month. A deleted row above gives its key and no month.
CREATE OR ALTER FUNCTION rpt.fn_MonthUnder (@ParentRowDefId int)
RETURNS TABLE
AS
RETURN
SELECT p.RowKey,
       CASE WHEN p.IsDeleted = 1 THEN NULL
            WHEN p.MonthNumber IS NOT NULL OR p.ParentRowDefId IS NULL THEN p.MonthNumber
            ELSE (SELECT u.MonthNumber FROM rpt.fn_MonthAbove(p.ParentRowDefId) AS u) END AS MonthNumber
  FROM cfg.RowDef AS p WITH (FORCESEEK)
 WHERE p.Id = @ParentRowDefId;
GO

-- The languages the names of the rows are written in, a table each. Nobody lists the languages of a template elsewhere, nor does this file.
CREATE OR ALTER FUNCTION rpt.fn_RowLanguages (@TableDefId int)
RETURNS TABLE
AS
RETURN
SELECT LOWER(k.Written) COLLATE Latin1_General_BIN2 AS Lang, k.Written
  FROM (SELECT DISTINCT CAST(j.[key] AS nvarchar(41)) COLLATE Latin1_General_BIN2 AS Written
          FROM cfg.RowDef AS rd
         CROSS APPLY OPENJSON(CASE WHEN ISJSON(rd.LabelL10n) = 1 THEN rd.LabelL10n ELSE N'{}' END) AS j
         WHERE rd.TableDefId = @TableDefId AND j.[type] = 1 AND j.[value] <> N'') AS k
 WHERE LEN(k.Written) BETWEEN 1 AND 40 AND k.Written NOT LIKE N'%[^A-Za-z0-9_-]%';
GO

-- The columns of a fixed row for a table view (rwd - its cfg.RowDef, rup - the row above it, joined last by their unique keys: a report that
-- asks for none of these columns reads neither). '' - the table has no fixed rows. Its names follow, with the other names (rpt.fn_NameColumnsSql).
-- F257: both rows by FORCESEEK. Where the server expects few rows of the view (statistics of the time before a load) it read ALL fixed rows for each
-- row of the view: 1 080 000 for 3 600 rows and 300 fixed ones, 0.47 s of processor instead of 0.06 s.
-- The price: with good statistics 14 538 pages and 58 ms for these rows, where reading the fixed rows once took 1 340 and 48.
CREATE OR ALTER FUNCTION rpt.fn_RowColumnsSql (@TableDefIds nvarchar(max))
RETURNS nvarchar(max)
AS
BEGIN
    IF NOT EXISTS (SELECT 1 FROM cfg.RowDef AS rd JOIN OPENJSON(N'[' + @TableDefIds + N']') AS j ON CAST(j.[value] AS int) = rd.TableDefId)
        RETURN N'';
    RETURN N',
       rup.RowKey AS _RowParentKey,
       CASE WHEN rwd.MonthNumber IS NOT NULL OR rwd.ParentRowDefId IS NULL OR rwd.IsDeleted = 1 THEN rwd.MonthNumber ELSE rup.MonthNumber END AS _RowMonth,
       CAST(CASE WHEN tot.RowDefId IS NOT NULL THEN N''Total''
                 ELSE CASE rwd.RowKind WHEN 0 THEN N''Group'' WHEN 1 THEN N''Item'' WHEN 2 THEN N''Balance'' WHEN 3 THEN N''Note'' WHEN 4 THEN N''Header'' END END AS nvarchar(10)) AS _RowKind';
END;
GO

-- F170: the languages a report can ask for, and the one that stands in where a name is missing (sys_ecr.Language). A language added there
-- is here at once; no other place of the report views lists languages.
CREATE OR ALTER FUNCTION rpt.fn_Languages ()
RETURNS TABLE
AS
RETURN
SELECT l.Code AS Language, l.Ordinal, l.IsActive, (SELECT MAX(d.Code) FROM sys_ecr.Language AS d WHERE d.IsDefault = 1) AS DefaultLanguage
  FROM sys_ecr.Language AS l;
GO

-- F170: a name in one language: in that language, else in the default one, else the code. A report never shows an empty name.
-- JSON_VALUE takes a language from a column only since SQL Server 2017, so the text is opened. Text that is no JSON is no name: the code then,
-- and the other records keep their names.
CREATE OR ALTER FUNCTION rpt.fn_NameIn (@Names nvarchar(max), @Code nvarchar(400), @Language nvarchar(8), @DefaultLanguage nvarchar(8))
RETURNS TABLE
AS
RETURN
SELECT CAST(COALESCE((SELECT MAX(NULLIF(j.[value], N'')) FROM OPENJSON(CASE WHEN ISJSON(@Names) = 1 THEN @Names END) AS j WHERE j.[key] COLLATE DATABASE_DEFAULT = @Language),
                     (SELECT MAX(NULLIF(j.[value], N'')) FROM OPENJSON(CASE WHEN ISJSON(@Names) = 1 THEN @Names END) AS j WHERE j.[key] COLLATE DATABASE_DEFAULT = @DefaultLanguage),
                     @Code) AS nvarchar(4000)) AS Name;
GO

-- F169: the names a document gave, in the other languages those of the template (SheetCopyNaming.Effective).
CREATE OR ALTER FUNCTION rpt.fn_NamesOver (@Own nvarchar(max), @Template nvarchar(max))
RETURNS TABLE
AS
RETURN
SELECT N'{' + STUFF((SELECT N',"' + STRING_ESCAPE(n.[key], 'json') + N'":"' + STRING_ESCAPE(n.[value], 'json') + N'"'
                       FROM (SELECT o.[key], o.[value] FROM OPENJSON(CASE WHEN ISJSON(@Own) = 1 THEN @Own END) AS o WHERE o.[value] <> N''
                             UNION ALL
                             SELECT t.[key], t.[value] FROM OPENJSON(CASE WHEN ISJSON(@Template) = 1 THEN @Template END) AS t
                              WHERE t.[value] <> N'' AND NOT EXISTS (SELECT 1 FROM OPENJSON(CASE WHEN ISJSON(@Own) = 1 THEN @Own END) AS o WHERE o.[key] = t.[key] AND o.[value] <> N'')) AS n
                      ORDER BY n.[key] FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 1, N'') + N'}' AS Names;
GO

-- F169: the names of the sheets a document renamed, in all languages (rpt.fn_NamesOver). Put together once for a sheet, not for each cell - that is
-- what the GROUP BY holds, and by it a report that does not ask for the names does not read them. A document has one original for a sheet (UQ of doc.DocumentSheet), so MAX chooses nothing.
CREATE OR ALTER FUNCTION rpt.fn_OwnSheetNames ()
RETURNS TABLE
AS
RETURN
SELECT g.DocumentId, g.SheetDefId, MAX(m.Names) AS Names
  FROM doc.DocumentSheet AS g
  JOIN cfg.SheetDef AS s ON s.Id = g.SheetDefId
 CROSS APPLY rpt.fn_NamesOver(g.NameOverrideL10n, s.NameL10n) AS m
 WHERE g.CopyOfId IS NULL AND g.NameOverrideL10n IS NOT NULL
 GROUP BY g.DocumentId, g.SheetDefId;
GO

-- The same for one sheet of one document, by the key, for a view that asks beside each of its rows: left to choose, the server read the sheets of all
-- documents for each row. No row: the document has not renamed the sheet. A renamed one has its names put together for each row, about 35 rows of JSON read:
-- as a table filled once per query a report of one document paid for the renamed sheets of all others (15 % more with 20,000 of them).
CREATE OR ALTER FUNCTION rpt.fn_OwnSheetName (@DocumentId bigint, @SheetDefId int)
RETURNS TABLE
AS
RETURN
SELECT m.Names
  FROM doc.DocumentSheet AS g WITH (FORCESEEK (UQ_DocumentSheet (DocumentId, SheetDefId)))
  JOIN cfg.SheetDef AS s WITH (FORCESEEK) ON s.Id = g.SheetDefId
 CROSS APPLY rpt.fn_NamesOver(g.NameOverrideL10n, s.NameL10n) AS m
 WHERE g.DocumentId = @DocumentId AND g.SheetDefId = @SheetDefId AND g.CopyOfId IS NULL AND g.NameOverrideL10n IS NOT NULL;
GO

-- F170: the kind of a column (Month, YearOfMonths, Common). YearOfMonths: its formula reads a month column of its own table, or a column that does, however
-- long the way is (quarters, the year, a share of it); added to the months such a column counts them again. The answer lies in the formulas of the
-- template and does not change once a version is published, so it is worked out once and stored: worked out in a view it went through all formulas,
-- for each cell where the server expected few cells. No row = not worked out yet, and the views say NULL then, never a kind that may be wrong.
IF OBJECT_ID(N'rpt.ColumnKind', N'U') IS NULL
    CREATE TABLE rpt.ColumnKind (
        ColumnDefId int          NOT NULL,
        Kind        nvarchar(12) NOT NULL,
        CONSTRAINT PK_ColumnKind PRIMARY KEY CLUSTERED (ColumnDefId));
GO

-- Writes rpt.ColumnKind: of one published version, or (NULL) of every published version that lacks a column there. Called by rpt.usp_GenerateTemplateViews
-- and at the end of this script, so an updated database has the kinds before the first report.
CREATE OR ALTER PROCEDURE rpt.usp_KeepColumnKinds @TemplateVersionId int = NULL
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    CREATE TABLE #columns (ColumnDefId int NOT NULL PRIMARY KEY, TableDefId int NOT NULL, IsMonth bit NOT NULL, OfMonths bit NOT NULL);
    INSERT INTO #columns (ColumnDefId, TableDefId, IsMonth, OfMonths)
    SELECT c.Id, c.TableDefId, c.IsMonthColumn, 0
      FROM cfg.TemplateVersion AS v
      JOIN cfg.SheetDef  AS s ON s.TemplateVersionId = v.Id
      JOIN cfg.TableDef  AS t ON t.SheetDefId = s.Id
      JOIN cfg.ColumnDef AS c ON c.TableDefId = t.Id
     WHERE v.Status IN (1, 2)
       AND (v.Id = @TemplateVersionId
            OR (@TemplateVersionId IS NULL
                AND EXISTS (SELECT 1 FROM cfg.SheetDef AS s2 JOIN cfg.TableDef AS t2 ON t2.SheetDefId = s2.Id JOIN cfg.ColumnDef AS c2 ON c2.TableDefId = t2.Id
                             WHERE s2.TemplateVersionId = v.Id AND NOT EXISTS (SELECT 1 FROM rpt.ColumnKind AS k WHERE k.ColumnDefId = c2.Id))));

    IF EXISTS (SELECT 1 FROM #columns)
    BEGIN
        CREATE TABLE #reads (ReadId int NOT NULL, ColumnDefId int NOT NULL, PRIMARY KEY (ReadId, ColumnDefId));
        INSERT INTO #reads (ReadId, ColumnDefId)
        SELECT DISTINCT dp.ColumnDefId, f.ColumnDefId
          FROM #columns AS c
          JOIN cfg.FormulaDef        AS f  ON f.TableDefId = c.TableDefId AND f.ColumnDefId = c.ColumnDefId AND f.IsDeleted = 0
          JOIN cfg.FormulaDependency AS dp ON dp.FormulaDefId = f.Id AND dp.SourceKind = 0 AND dp.DependsOnKind = 0 AND COALESCE(dp.PeriodOffset, 0) = 0
          JOIN #columns              AS r  ON r.ColumnDefId = dp.ColumnDefId AND r.TableDefId = c.TableDefId AND r.ColumnDefId <> c.ColumnDefId;

        -- From the months on, one step of formulas at a time; ends when a step adds nothing.
        DECLARE @added int = 1;
        WHILE @added > 0
        BEGIN
            UPDATE c SET OfMonths = 1
              FROM #columns AS c
             WHERE c.OfMonths = 0
               AND EXISTS (SELECT 1 FROM #reads AS d JOIN #columns AS r ON r.ColumnDefId = d.ReadId AND (r.IsMonth = 1 OR r.OfMonths = 1) WHERE d.ColumnDefId = c.ColumnDefId);
            SET @added = @@ROWCOUNT;
        END

        MERGE rpt.ColumnKind WITH (HOLDLOCK) AS k
        USING (SELECT ColumnDefId, CASE WHEN IsMonth = 1 THEN N'Month' WHEN OfMonths = 1 THEN N'YearOfMonths' ELSE N'Common' END AS Kind FROM #columns) AS n
           ON n.ColumnDefId = k.ColumnDefId
         WHEN MATCHED AND k.Kind <> n.Kind THEN UPDATE SET Kind = n.Kind
         WHEN NOT MATCHED THEN INSERT (ColumnDefId, Kind) VALUES (n.ColumnDefId, n.Kind);
    END

    DELETE k FROM rpt.ColumnKind AS k WHERE NOT EXISTS (SELECT 1 FROM cfg.ColumnDef AS c WHERE c.Id = k.ColumnDefId);
END;
GO


-- F170: the name of the record (@Kind 5) or of the unit (7) whose key is @Value, in one language: that language, else the default one, else the code.
-- @Value NULL - only the name of nm, for a query that has already found the record.
-- Text that is no JSON is no name: that record shows its code, and the view is read.
CREATE OR ALTER FUNCTION rpt.fn_LinkNameSql (@Kind tinyint, @Value nvarchar(max), @Language nvarchar(8), @DefaultLanguage nvarchar(8))
RETURNS nvarchar(max)
AS
BEGIN
    DECLARE @names nvarchar(20) = CASE @Kind WHEN 5 THEN N'nm.DisplayL10n' WHEN 7 THEN N'nm.NameL10n' END;
    DECLARE @json nvarchar(100) = N'CASE WHEN ISJSON(' + @names + N') = 1 THEN ' + @names + N' END';
    DECLARE @name nvarchar(max) = N'COALESCE(NULLIF(JSON_VALUE(' + @json + N', N''$."' + @Language + N'"''), N''''), '
           + CASE WHEN @DefaultLanguage IS NULL OR @DefaultLanguage = @Language THEN N'' ELSE N'NULLIF(JSON_VALUE(' + @json + N', N''$."' + @DefaultLanguage + N'"''), N''''), ' END
           + N'nm.Code)';
    RETURN CASE WHEN @Value IS NULL THEN @name
                ELSE N'(SELECT ' + @name + N' FROM ' + CASE @Kind WHEN 5 THEN N'dic.RegistryEntry' ELSE N'uom.Unit' END + N' AS nm WHERE nm.Id = ' + @Value + N')' END;
END;
GO

-- F170: what an administrator is told about the names a view has no room for: how many, and which, as many as fit. @Names - JSON of n. NULL - all fit.
CREATE OR ALTER FUNCTION rpt.fn_NamesLeftOut (@Names nvarchar(max))
RETURNS nvarchar(1500)
AS
BEGIN
    DECLARE @list nvarchar(max) = STUFF((SELECT N', ' + n.Name FROM (SELECT CAST(j.[key] AS int) AS No, JSON_VALUE(j.[value], N'$.n') AS Name FROM OPENJSON(@Names) AS j) AS n
                                          ORDER BY n.No FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 2, N'');
    RETURN CAST((SELECT COUNT(*) FROM OPENJSON(@Names)) AS nvarchar(10)) + N' names of links, sheets or rows left out, the view has no room for them (1024 columns, a row of 8060 bytes): '
           + CASE WHEN LEN(@list) > 1200 THEN LEFT(@list, 1200) + N'...' ELSE @list END;
END;
GO

-- The same as one line for the head of the view, where whoever writes a report finds it, and out of the head again: a run that finds nothing changed
-- does not count the names anew and still has to tell the health card. NULL - the view has all its names.
CREATE OR ALTER FUNCTION rpt.fn_NamesLeftOutLine (@LeftOut nvarchar(1500))
RETURNS nvarchar(1700)
AS
BEGIN
    RETURN COALESCE(N'
-- No room: ' + REPLACE(REPLACE(@LeftOut, CHAR(13), N' '), CHAR(10), N' ') + N'. Join rpt.v_RegistryEntryName or rpt.v_UnitName by the id; the name of the sheet is in _SheetDisplayName.', N'');
END;
GO

CREATE OR ALTER FUNCTION rpt.fn_NamesLeftOutOf (@View sysname)
RETURNS nvarchar(1500)
AS
BEGIN
    DECLARE @head nvarchar(4000) = LEFT(OBJECT_DEFINITION(OBJECT_ID(N'rpt.' + QUOTENAME(@View), N'V')), 4000);
    DECLARE @p int = CHARINDEX(N'-- No room: ', @head);
    RETURN CASE WHEN @p > 0 THEN SUBSTRING(@head, @p + 12, CHARINDEX(N'. Join ', @head + N'. Join ', @p) - @p - 12) END;
END;
GO

-- F161, F170: the names a table view gives, each in every language: _RowName_ of the fixed row (rwd; the languages it is written in),
-- _SheetName_ of the sheet as the page shows it (gsn - the name the document gave it), <Code>_Name_ of a link or a unit that is not of one month.
-- They come last, all in one list: a name the view has keeps its place, whatever kind it is, and new ones follow. A column of the template
-- with such a name keeps it, ours is left out; so does the key or the text the view gives beside a column (<Code>_Id, <Code>_Text), whatever the
-- letters: @Columns - the text of the columns of the view so far. Left out is also what does not fit: @Room - how many fit beside the other columns (a view holds 1024).
-- @Bytes - the bytes a filled row has left for names (rpt.fn_ViewRowBytes): a report that sorts or groups by a tool keeps rows of 8,060 bytes at most
-- (error 511), whatever the type of the column, so a name that would not fit is left out, never a number. 150 bytes a name: 74 letters. A name goes in
-- all languages or in none. The names of rows (they were there before the others), the mark of a late row (Grp -1, no name at all) and a name the view has already stay.
-- @Links - the links and units, JSON of c (code), k (5 link, 7 unit), e (the value in the view). A text that is no JSON is no name: one record loses its name,
-- not the report its view (F238; the override of the document, gsn.NameOverride, is asked for that where it is read).
-- Joins - one lookup for all links of the table and one for all its units, whatever the number of columns and languages: they go last in the
-- FROM of the view. Each gives exactly one line, so a report that asks for no name reads nothing. A lookup for each name in the list of columns
-- was one more join for the server to place: with 6 links in 3 languages it needed 93 s for the plan of a wide view instead of 9.
CREATE OR ALTER FUNCTION rpt.fn_NameColumnsSql (@TableDefIds nvarchar(max), @ViewName sysname, @Room int, @Bytes int, @Links nvarchar(max), @Columns nvarchar(max))
RETURNS @r TABLE (Sql nvarchar(max) NOT NULL, LeftOut nvarchar(1500) NULL, Joins nvarchar(max) NOT NULL)
AS
BEGIN
    DECLARE @old int = OBJECT_ID(N'rpt.' + QUOTENAME(@ViewName), N'V');
    DECLARE @t TABLE (Id int NOT NULL PRIMARY KEY, SheetName nvarchar(max) NULL, SheetCode nvarchar(400) NOT NULL);
    INSERT INTO @t (Id, SheetName, SheetCode)
    SELECT td.Id, CASE WHEN ISJSON(sd.NameL10n) = 1 THEN sd.NameL10n END, sd.Code
      FROM (SELECT DISTINCT CAST(j.[value] AS int) AS Id FROM OPENJSON(N'[' + @TableDefIds + N']') AS j) AS i
      JOIN cfg.TableDef AS td ON td.Id = i.Id
      JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId;

    -- What the view may give. Grp, Ord, LangOrd - the place of a new name.
    DECLARE @c TABLE (Name nvarchar(200) NOT NULL PRIMARY KEY, Grp int NOT NULL, Ord int NOT NULL, LangOrd int NOT NULL, Expr nvarchar(max) NOT NULL);

    DECLARE @l TABLE (Lang nvarchar(40) COLLATE Latin1_General_BIN2 NOT NULL, Written nvarchar(40) COLLATE Latin1_General_BIN2 NOT NULL, TableDefId int NOT NULL,
                      PRIMARY KEY (Lang, Written));
    INSERT INTO @l (Lang, Written, TableDefId)
    SELECT l.Lang, l.Written, MIN(t.Id) FROM @t AS t CROSS APPLY rpt.fn_RowLanguages(t.Id) AS l GROUP BY l.Lang, l.Written;
    INSERT INTO @c (Name, Grp, Ord, LangOrd, Expr)
    SELECT N'_RowName_' + g.Lang, 0, g.TableDefId, 0,
           N'COALESCE(' + (SELECT N'NULLIF(JSON_VALUE(CASE WHEN ISJSON(rwd.LabelL10n) = 1 THEN rwd.LabelL10n END, N''$."' + w.Written + N'"''), N''''), ' AS [text()] FROM @l AS w WHERE w.Lang = g.Lang
                            ORDER BY w.Written FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)') + N'NULL)'
      FROM (SELECT Lang, MIN(TableDefId) AS TableDefId FROM @l GROUP BY Lang) AS g;

    DECLARE @lang TABLE (Language nvarchar(8) NOT NULL PRIMARY KEY, Ordinal int NOT NULL, IsActive bit NOT NULL, Def nvarchar(8) NULL, Sheet nvarchar(max) NULL);
    INSERT INTO @lang (Language, Ordinal, IsActive, Def)
    SELECT l.Language, l.Ordinal, l.IsActive, l.DefaultLanguage FROM rpt.fn_Languages() AS l WHERE l.Language NOT LIKE N'%[^A-Za-z0-9_-]%';
    INSERT INTO @lang (Language, Ordinal, IsActive) VALUES (N'', 0, 0);   -- the code of the sheet
    -- The name of the sheet in the template: a published version does not change, so it stands in the text; different ones by the table of the row.
    DECLARE @w TABLE (Language nvarchar(8) NOT NULL, TableDefId int NOT NULL, Txt nvarchar(max) NOT NULL, PRIMARY KEY (Language, TableDefId));
    INSERT INTO @w (Language, TableDefId, Txt)
    SELECT l.Language, t.Id, MAX(j.[value]) FROM @t AS t CROSS JOIN @lang AS l CROSS APPLY OPENJSON(t.SheetName) AS j
     WHERE l.Language <> N'' AND j.[type] = 1 AND j.[value] <> N'' AND j.[key] COLLATE DATABASE_DEFAULT = l.Language GROUP BY l.Language, t.Id
    UNION ALL
    SELECT N'', t.Id, t.SheetCode FROM @t AS t;
    UPDATE l SET Sheet = CASE WHEN s.N = (SELECT COUNT(*) FROM @t) AND s.Lo = s.Hi THEN N'N''' + REPLACE(s.Lo, N'''', N'''''') + N''''
                              WHEN s.N > 0 THEN N'CASE ti.TableDefId' + (SELECT N' WHEN ' + CAST(w.TableDefId AS nvarchar(10)) + N' THEN N''' + REPLACE(w.Txt, N'''', N'''''') + N''''
                                                                           FROM @w AS w WHERE w.Language = l.Language ORDER BY w.TableDefId
                                                                            FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)') + N' END' END
      FROM @lang AS l
     CROSS APPLY (SELECT COUNT(*) AS N, MIN(w.Txt COLLATE Latin1_General_BIN2) AS Lo, MAX(w.Txt COLLATE Latin1_General_BIN2) AS Hi FROM @w AS w WHERE w.Language = l.Language) AS s;
    INSERT INTO @c (Name, Grp, Ord, LangOrd, Expr)
    SELECT N'_SheetName_' + l.Language, 1, 0, l.Ordinal,
           N'COALESCE(NULLIF(JSON_VALUE(gsn.NameOverride, N''$."' + l.Language + N'"''), N''''), ' + COALESCE(l.Sheet + N', ', N'')
           + CASE WHEN l.Def IS NULL OR l.Def = l.Language THEN N'' ELSE N'NULLIF(JSON_VALUE(gsn.NameOverride, N''$."' + l.Def + N'"''), N''''), ' + COALESCE(d.Sheet + N', ', N'') END
           + (SELECT k.Sheet FROM @lang AS k WHERE k.Language = N'') + N')'
      FROM @lang AS l LEFT JOIN @lang AS d ON d.Language = l.Def
     WHERE l.Language <> N'' AND (l.IsActive = 1 OR EXISTS (SELECT 1 FROM sys.columns AS o WHERE o.object_id = @old AND o.name COLLATE DATABASE_DEFAULT = N'_SheetName_' + l.Language));

    -- LangNo - the language in the lookup; a name is <lookup>.n<link>_<language>.
    DECLARE @n TABLE (Name nvarchar(200) NOT NULL PRIMARY KEY, Kind tinyint NOT NULL, LinkNo int NOT NULL, LangNo int NOT NULL);
    INSERT INTO @n (Name, Kind, LinkNo, LangNo)
    SELECT n.Name, k.Kind, k.No, l.No
      FROM (SELECT CAST(j.[key] AS int) AS No, i.c AS Code, i.k AS Kind
              FROM OPENJSON(COALESCE(@Links, N'[]')) AS j CROSS APPLY OPENJSON(j.[value]) WITH (c nvarchar(128), k tinyint) AS i) AS k
     CROSS JOIN (SELECT x.Language, x.IsActive, CAST(ROW_NUMBER() OVER (ORDER BY x.Ordinal, x.Language) AS int) AS No FROM @lang AS x WHERE x.Language <> N'') AS l
     CROSS APPLY (SELECT k.Code + N'_Name_' + l.Language AS Name) AS n
     WHERE LEN(n.Name) <= 128 AND k.Kind IN (5, 7)
       AND (l.IsActive = 1 OR EXISTS (SELECT 1 FROM sys.columns AS o WHERE o.object_id = @old AND o.name COLLATE DATABASE_DEFAULT = n.Name))
       AND NOT EXISTS (SELECT 1 FROM cfg.ColumnDef AS cd JOIN @t AS t ON t.Id = cd.TableDefId WHERE cd.IsDeleted = 0 AND cd.Code = n.Name)
       AND CHARINDEX(N' AS ' + QUOTENAME(n.Name), COALESCE(@Columns, N'')) = 0;
    INSERT INTO @c (Name, Grp, Ord, LangOrd, Expr)
    SELECT n.Name, 2, n.LinkNo, n.LangNo, CONCAT(CASE n.Kind WHEN 5 THEN N'lnr' ELSE N'lnu' END, N'.n', n.LinkNo, N'_', n.LangNo) FROM @n AS n;

    -- F13: the page of a year keeps a row added after the approval of its month (always the first of the year). Until the month is returned its sums leave the
    -- row out in the columns of that month and of no month; in the columns of the other months the row counts (LateRows.AreLeftOutOf). The view keeps the row
    -- and says so for the first two; W_m says it month by month (rpt.usp_GenerateMonthView). Only where a version of a year page is in the view: a table for each month leaves the row out. Among the names, so that it keeps its place.
    DECLARE @year TABLE (Id int NOT NULL PRIMARY KEY, IsApproved bit NOT NULL);
    INSERT INTO @year (Id, IsApproved)
    SELECT t.Id, CASE WHEN tv.WorkflowMode <> 1 THEN 1 ELSE 0 END
      FROM @t AS t JOIN cfg.TableDef AS td ON td.Id = t.Id JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
      JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId AND tv.Layout = 1;
    DECLARE @approved nvarchar(max) = STUFF((SELECT N', ' + CAST(y.Id AS nvarchar(10)) FROM @year AS y WHERE y.IsApproved = 1 ORDER BY y.Id
                                                FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 2, N'');
    INSERT INTO @c (Name, Grp, Ord, LangOrd, Expr)
    SELECT N'_AddedAfterApproval', -1, 0, 0,
           CASE WHEN @approved IS NULL THEN N'CAST(0 AS bit)'
                ELSE N'CAST(CASE WHEN ' + CASE WHEN EXISTS (SELECT 1 FROM @t AS t WHERE t.Id NOT IN (SELECT y.Id FROM @year AS y WHERE y.IsApproved = 1))
                                               THEN N'ti.TableDefId IN (' + @approved + N') AND ' ELSE N'' END
                     + N'ISNULL(a.ApprovedRowMark, 9223372036854775807) < r.Id AND EXISTS (SELECT 1 FROM rpt.fn_LateRow(0, r.Id, a.ApprovedRowMark, 0, 0, '
                     + N'ti.SheetCopyId, d.ProjectId, ti.PeriodKey, ti.Id) AS late) THEN 1 ELSE 0 END AS bit)' END
     WHERE EXISTS (SELECT 1 FROM @year);

    DECLARE @o TABLE (No int NOT NULL PRIMARY KEY, Name nvarchar(200) NOT NULL, Expr nvarchar(max) NOT NULL, Grp int NOT NULL, Ord int NOT NULL, Stays bit NOT NULL, LeftOut bit NOT NULL);
    INSERT INTO @o (No, Name, Expr, Grp, Ord, Stays, LeftOut)
    SELECT ROW_NUMBER() OVER (ORDER BY COALESCE(o.column_id, 100000), c.Grp, c.Ord, c.LangOrd, c.Name), c.Name, c.Expr, c.Grp, c.Ord,
           CASE WHEN c.Grp <= 0 OR o.column_id IS NOT NULL THEN 1 ELSE 0 END, 0
      FROM @c AS c LEFT JOIN sys.columns AS o ON o.object_id = @old AND o.name COLLATE DATABASE_DEFAULT = c.Name;
    -- The mark is no name: a report needs it to get the sum of the page, so it takes its place first (@Room is 5 at least).
    UPDATE o SET LeftOut = 1 FROM @o AS o
     WHERE o.Grp >= 0 AND (o.No + CASE WHEN EXISTS (SELECT 1 FROM @o AS m WHERE m.Grp < 0 AND m.No > o.No) THEN 1 ELSE 0 END > @Room OR (o.Stays = 0 AND o.No * 150 > @Bytes));
    UPDATE o SET LeftOut = 1 FROM @o AS o WHERE o.Stays = 0 AND EXISTS (SELECT 1 FROM @o AS x WHERE x.Grp = o.Grp AND x.Ord = o.Ord AND x.LeftOut = 1);
    DELETE n FROM @n AS n JOIN @o AS o ON o.Name = n.Name WHERE o.LeftOut = 1;
    -- By FORCESEEK, as the fixed rows: a record is searched by its key, also where the server expects few of them.
    DECLARE @joins nvarchar(max) = COALESCE((
        SELECT CONCAT(CAST(N'' AS nvarchar(max)), N'
OUTER APPLY (SELECT ', STUFF((SELECT CONCAT(N', MAX(CASE WHEN k.N = ', n.LinkNo, N' THEN k.l', n.LangNo, N' END) AS n', n.LinkNo, N'_', n.LangNo) AS [text()]
                               FROM @n AS n WHERE n.Kind = s.Kind ORDER BY n.LinkNo, n.LangNo FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 2, N''), N'
               FROM (SELECT v.N', (SELECT CONCAT(N', ', rpt.fn_LinkNameSql(s.Kind, NULL, l.Language, l.Def), N' AS l', l.No) AS [text()]
                                     FROM (SELECT x.Language, x.Def, CAST(ROW_NUMBER() OVER (ORDER BY x.Ordinal, x.Language) AS int) AS No FROM @lang AS x WHERE x.Language <> N'') AS l
                                    WHERE EXISTS (SELECT 1 FROM @n AS n WHERE n.Kind = s.Kind AND n.LangNo = l.No)
                                    ORDER BY l.No FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N'
                       FROM (VALUES ', STUFF((SELECT CONCAT(N', (', CAST(j.[key] AS int), N', ', i.e, N')') AS [text()]
                                                FROM OPENJSON(COALESCE(@Links, N'[]')) AS j CROSS APPLY OPENJSON(j.[value]) WITH (e nvarchar(max)) AS i
                                               WHERE EXISTS (SELECT 1 FROM @n AS n WHERE n.Kind = s.Kind AND n.LinkNo = CAST(j.[key] AS int))
                                               ORDER BY CAST(j.[key] AS int) FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 2, N''), N') AS v (N, Id)
                       JOIN ', s.Source, N' AS nm WITH (FORCESEEK) ON nm.Id = v.Id) AS k) AS ', s.Alias) AS [text()]
          FROM (VALUES (5, N'dic.RegistryEntry', N'lnr'), (7, N'uom.Unit', N'lnu')) AS s (Kind, Source, Alias)
         WHERE EXISTS (SELECT 1 FROM @n AS n WHERE n.Kind = s.Kind)
         ORDER BY s.Kind FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N'');
    INSERT INTO @r (Sql, LeftOut, Joins)
    SELECT COALESCE((SELECT N',
       ' + o.Expr + N' AS ' + QUOTENAME(o.Name) FROM @o AS o WHERE o.LeftOut = 0 ORDER BY o.No FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
           rpt.fn_NamesLeftOut((SELECT o.Name AS n FROM @o AS o WHERE o.LeftOut = 1 ORDER BY o.No FOR JSON PATH)), @joins;
    RETURN;
END;
GO

-- R4, late rows (LateRowRule in C#): is the row later than the approval of its month? Only the first month of the year holds rows added
-- after its approval, only in the original of the sheet and only rows that somebody added, not rows of the template. In a year layout the
-- first month carries the values of the whole year, so there the row stays, as on the page. Without a mark nothing is late.
-- The one place of the rule in the report views: a row comes back if the row is late. @Archived - in which table the row lies.
-- A view asks only for a row above the mark: NOT (ISNULL(mark, the largest bigint) < id AND EXISTS (this)). Written as NOT EXISTS (this)
-- the server kept the answers of every cell in a worktable: three times the reads for all cells of a base without one late row.
CREATE OR ALTER FUNCTION rpt.fn_LateRow (
    @Archived bit, @RowId bigint, @ApprovedRowMark bigint, @Layout tinyint, @WorkflowMode tinyint, @SheetCopyId bigint, @ProjectId int,
    @PeriodKey int, @TableInstanceId bigint)
RETURNS TABLE
AS
RETURN
SELECT added.Late
  FROM (SELECT 1 AS Late FROM doc.TableRow AS lr
         WHERE @Archived = 0 AND lr.PeriodKey = @PeriodKey AND lr.Id = @RowId AND lr.RowDefId IS NULL
        UNION ALL
        SELECT 1 FROM arc.TableRow AS lr
         WHERE @Archived = 1 AND lr.PeriodKey = @PeriodKey AND lr.TableInstanceId = @TableInstanceId AND lr.Id = @RowId AND lr.RowDefId IS NULL) AS added
 WHERE @RowId > @ApprovedRowMark AND @Layout <> 1 AND @WorkflowMode <> 1 AND @SheetCopyId IS NULL
   AND NOT EXISTS (SELECT 1 FROM doc.Period AS f
                    WHERE f.ProjectId = @ProjectId AND f.PeriodKey > (@PeriodKey / 100) * 100 AND f.PeriodKey < @PeriodKey);
GO

-- fx-archive-return-cut-off: the months that are read from the archive (arc.*); every other month is read from doc.*. One answer for both
-- parts of a view, so a month is never in both and never in none. The archive must hold the period, and then either
--   * the last COMPLETED transfer that covers the month moved it there (ArchiveAwareCellReader.IsArchivedAsync): while a year is being
--     returned, or after its return was cut off, doc.* holds only a part of it, so a row found there proves nothing;
--   * or the project has no table of the month in doc.*: the move empties doc.* before it closes its run. No run is needed for that.
-- The return clears the archive in ONE transaction and closes its run after it: from then on the period isn't held, and the month is in doc.*.
-- rpt.fn_MonthArchived says it for one month (one line: the archive), rpt.fn_ArchivedMonths for all of them.
CREATE OR ALTER FUNCTION rpt.fn_MonthArchived (@ProjectId int, @PeriodKey int)
RETURNS TABLE
AS
RETURN
SELECT CAST(1 AS bit) AS IsArchived
 WHERE EXISTS (SELECT 1 FROM arc.TableInstance AS kept WHERE kept.PeriodKey = @PeriodKey)
   AND (N'ToArchive' = (SELECT TOP (1) r.Direction FROM itg.ArchiveRun AS r
                         WHERE r.ProjectId = @ProjectId AND r.[Status] = N'Completed'
                           AND @PeriodKey BETWEEN r.FromPeriodKey AND r.ToPeriodKey
                         ORDER BY r.StartedAt DESC, r.Id DESC)
        OR NOT EXISTS (SELECT 1 FROM doc.TableInstance AS live JOIN doc.Document AS ld ON ld.Id = live.DocumentId
                        WHERE live.PeriodKey = @PeriodKey AND ld.ProjectId = @ProjectId));
GO

-- A table that is filled once per part of a view, on purpose: written into the views, the log would be searched for every sheet or row.
-- Without an archived year it is empty, and so is the archive part.
CREATE OR ALTER FUNCTION rpt.fn_ArchivedMonths ()
RETURNS @months TABLE (ProjectId int NOT NULL, PeriodKey int NOT NULL,
                       INDEX IX_ArchivedMonths UNIQUE CLUSTERED (ProjectId, PeriodKey))   -- its own name, see rpt.fn_HiddenRows
AS
BEGIN
    INSERT @months (ProjectId, PeriodKey)
    SELECT p.ProjectId, p.PeriodKey
      FROM doc.Period AS p
     CROSS APPLY rpt.fn_MonthArchived(p.ProjectId, p.PeriodKey) AS x;
    RETURN;
END;
GO

-- F60: a column that was added to the template after a month had been approved is no part of what was approved (LateColumnRule in C#; the pairs are
-- wf.ApprovedLateColumn, written when a document moves to the new version). The approvals in force and the columns of their own sheet they leave
-- out. Read as a set: joined, never asked for every row. Without such columns the table is empty and costs nothing.
CREATE OR ALTER FUNCTION rpt.fn_LateColumns ()
RETURNS TABLE
AS
RETURN
SELECT l.ApprovalStateId, l.ColumnDefId, a.DocumentId, a.SheetDefId, a.PeriodKey, a.SheetCopyId, a.Status, cd.TableDefId, cd.IsMonthColumn, td.LayoutKind, tv.Layout
  FROM wf.ApprovedLateColumn AS l
  JOIN wf.ApprovalState AS a ON a.Id = l.ApprovalStateId
  JOIN cfg.ColumnDef AS cd ON cd.Id = l.ColumnDefId
  JOIN cfg.TableDef AS td ON td.Id = cd.TableDefId AND td.SheetDefId = a.SheetDefId
  JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
  JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId
 WHERE a.Status = 2 AND tv.WorkflowMode <> 1;
GO

-- F60: a value kept once for the year lies in its first month. When the approval of that month leaves the column out, the value is shown under the
-- first month of the year that has it (ShownIn), once and with the status of that month. No line: every month was approved without the column. IsArchived
-- is asked for these months only: to fill rpt.fn_ArchivedMonths once more would double the price of a report of one document, with or without such columns.
CREATE OR ALTER FUNCTION rpt.fn_LateYearValues ()
RETURNS TABLE
AS
RETURN
SELECT p.Id AS ProjectId, f.DocumentId, f.PeriodKey, f.TableDefId, f.ColumnDefId, o.ShownIn, CAST(ISNULL(ar.IsArchived, 0) AS bit) AS IsArchived
  FROM rpt.fn_LateColumns() AS f
  JOIN doc.Document AS d ON d.Id = f.DocumentId
  JOIN doc.Project AS p ON p.Id = d.ProjectId AND p.PeriodKind = 0
 CROSS APPLY (SELECT TOP (1) pe.PeriodKey AS ShownIn
                FROM doc.Period AS pe
               WHERE pe.ProjectId = p.Id AND pe.PeriodKey BETWEEN f.PeriodKey + 1 AND f.PeriodKey / 100 * 100 + 12
                 AND NOT EXISTS (SELECT 1 FROM wf.ApprovalState AS st JOIN wf.ApprovedLateColumn AS x ON x.ApprovalStateId = st.Id AND x.ColumnDefId = f.ColumnDefId
                                  WHERE st.DocumentId = f.DocumentId AND st.SheetDefId = f.SheetDefId AND st.PeriodKey = pe.PeriodKey AND st.SheetCopyId IS NULL
                                    AND st.Status = f.Status)
               ORDER BY pe.PeriodKey) AS o
 OUTER APPLY rpt.fn_MonthArchived(p.Id, f.PeriodKey) AS ar
 WHERE f.Layout = 1 AND f.LayoutKind IN (0, 3) AND f.IsMonthColumn = 0 AND f.SheetCopyId IS NULL
   AND NOT EXISTS (SELECT 1 FROM doc.Period AS e WHERE e.ProjectId = p.Id AND e.PeriodKey BETWEEN f.PeriodKey / 100 * 100 + 1 AND f.PeriodKey - 1);
GO

-- F60: the cells of these values, wherever the year lies. Without such columns nothing is read.
CREATE OR ALTER FUNCTION rpt.fn_LateYearCells ()
RETURNS TABLE
AS
RETURN
SELECT mv.ProjectId, mv.DocumentId, mv.PeriodKey, mv.ShownIn, mv.TableDefId, mv.ColumnDefId, CAST(0 AS bit) AS IsArchived, r.Id AS RowId, r.RowKey, r.Ordinal,
       cv.ValueString, cv.ValueNumeric, cv.ValueDate, cv.ValueBool, cv.ValueRegistryEntryId, cv.ValueUnitId, cv.IsCalculated, ti.Id AS TableInstanceId
  FROM rpt.fn_LateYearValues() AS mv
  JOIN doc.TableInstance AS ti ON ti.PeriodKey = mv.PeriodKey AND ti.DocumentId = mv.DocumentId AND ti.TableDefId = mv.TableDefId AND ti.SheetCopyId IS NULL
  JOIN doc.TableRow AS r ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id AND r.IsDeleted = 0
  JOIN doc.CellValue AS cv ON cv.PeriodKey = r.PeriodKey AND cv.TableRowId = r.Id AND cv.ColumnDefId = mv.ColumnDefId AND cv.IsEmpty = 0
 WHERE mv.IsArchived = 0
UNION ALL
SELECT mv.ProjectId, mv.DocumentId, mv.PeriodKey, mv.ShownIn, mv.TableDefId, mv.ColumnDefId, CAST(1 AS bit), r.Id, r.RowKey, r.Ordinal,
       cv.ValueString, cv.ValueNumeric, cv.ValueDate, cv.ValueBool, cv.ValueRegistryEntryId, cv.ValueUnitId, cv.IsCalculated, ti.Id AS TableInstanceId
  FROM rpt.fn_LateYearValues() AS mv
  JOIN arc.TableInstance AS ti ON ti.PeriodKey = mv.PeriodKey AND ti.DocumentId = mv.DocumentId AND ti.TableDefId = mv.TableDefId AND ti.SheetCopyId IS NULL
  JOIN arc.TableRow AS r ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id AND r.IsDeleted = 0
  JOIN arc.CellValue AS cv ON cv.PeriodKey = r.PeriodKey AND cv.TableRowId = r.Id AND cv.ColumnDefId = mv.ColumnDefId AND cv.IsEmpty = 0
 WHERE mv.IsArchived = 1;
GO

-- F60: the columns of a table, not of one month, that another published version of the template does not have, earlier or later: a document can be approved on that
-- one and moved to this one, whatever the order of the two. Only these can be missing in an approval, so only for them a table view asks; which approval leaves one
-- out, only wf.ApprovedLateColumn says. A template with one version has none, and its views stay as they were.
-- The other versions are read once and counted per code, not searched for each column: with 27 versions that search was half of the time of the generation.
CREATE OR ALTER FUNCTION rpt.fn_ColumnsAddedLater (@TableDefId int)
RETURNS TABLE
AS
RETURN
SELECT c.ColumnDefId, c.Code
  FROM cfg.TableDef AS td
  JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
  JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId AND tv.WorkflowMode <> 1
  CROSS APPLY (SELECT COUNT(*) AS N FROM cfg.TemplateVersion AS e WHERE e.TemplateId = tv.TemplateId AND e.Id <> tv.Id AND e.Status IN (1, 2)) AS o
  CROSS APPLY (SELECT cd.Id AS ColumnDefId, cd.Code
                 FROM cfg.ColumnDef AS cd
                 -- TOP: counted for the one table. Without it the server may count the columns of all tables first, for each table asked about.
                 LEFT JOIN (SELECT TOP (2147483647) ec.Code, COUNT(*) AS N
                              FROM cfg.TemplateVersion AS e
                              JOIN cfg.SheetDef AS es ON es.TemplateVersionId = e.Id AND es.Code = sd.Code AND es.IsDeleted = 0
                              JOIN cfg.TableDef AS et ON et.SheetDefId = es.Id AND et.Code = td.Code AND et.IsDeleted = 0
                              JOIN cfg.ColumnDef AS ec ON ec.TableDefId = et.Id AND ec.IsDeleted = 0
                             WHERE e.TemplateId = tv.TemplateId AND e.Id <> tv.Id AND e.Status IN (1, 2)
                             GROUP BY ec.Code) AS h ON h.Code = cd.Code
                WHERE cd.TableDefId = td.Id AND cd.IsDeleted = 0 AND cd.IsMonthColumn = 0 AND COALESCE(h.N, 0) < o.N) AS c
 WHERE td.Id = @TableDefId AND o.N > 0;
GO

-- The same rule for all tables of a template at once (NULL - of all templates). Who goes through many tables asks here: every column is read once,
-- while the function above reads the table in all versions for each table asked about. On a base with 26 published versions that was a minute a pass.
-- A code stands once in a table, a table once in a sheet, a sheet once in a version (unique keys), so rows are versions. Read it once into a
-- table: joined to other tables the server may ask it again for each of their rows.
CREATE OR ALTER FUNCTION rpt.fn_ColumnsAddedLaterOf (@TemplateId int)
RETURNS @late TABLE (
    TemplateVersionId int NOT NULL, TableDefId int NOT NULL, ColumnDefId int NOT NULL, Code nvarchar(100) COLLATE DATABASE_DEFAULT NOT NULL,
    INDEX IX_ColumnsAddedLater UNIQUE CLUSTERED (TemplateVersionId, ColumnDefId))   -- its own name, see rpt.fn_HiddenRows
AS
BEGIN
    INSERT INTO @late (TemplateVersionId, TableDefId, ColumnDefId, Code)
    SELECT me.Id, td.Id, cd.Id, cd.Code
      FROM cfg.TemplateVersion AS me
      JOIN (SELECT e.TemplateId, COUNT(*) AS N FROM cfg.TemplateVersion AS e WHERE e.Status IN (1, 2) GROUP BY e.TemplateId) AS o ON o.TemplateId = me.TemplateId
      JOIN cfg.SheetDef AS sd ON sd.TemplateVersionId = me.Id
      JOIN cfg.TableDef AS td ON td.SheetDefId = sd.Id
      JOIN cfg.ColumnDef AS cd ON cd.TableDefId = td.Id AND cd.IsDeleted = 0 AND cd.IsMonthColumn = 0
      LEFT JOIN (SELECT e.TemplateId, es.Code AS SheetCode, et.Code AS TableCode, ec.Code, COUNT(*) AS N
                   FROM cfg.TemplateVersion AS e
                   JOIN cfg.SheetDef AS es ON es.TemplateVersionId = e.Id AND es.IsDeleted = 0
                   JOIN cfg.TableDef AS et ON et.SheetDefId = es.Id AND et.IsDeleted = 0
                   JOIN cfg.ColumnDef AS ec ON ec.TableDefId = et.Id AND ec.IsDeleted = 0
                  WHERE e.Status IN (1, 2) AND (@TemplateId IS NULL OR e.TemplateId = @TemplateId)
                  GROUP BY e.TemplateId, es.Code, et.Code, ec.Code) AS h
             ON h.TemplateId = me.TemplateId AND h.SheetCode = sd.Code AND h.TableCode = td.Code AND h.Code = cd.Code
     WHERE me.WorkflowMode <> 1 AND (@TemplateId IS NULL OR me.TemplateId = @TemplateId)
       -- Both without the version itself.
       AND COALESCE(h.N, 0) - CASE WHEN me.Status IN (1, 2) AND sd.IsDeleted = 0 AND td.IsDeleted = 0 THEN 1 ELSE 0 END
           < o.N - CASE WHEN me.Status IN (1, 2) THEN 1 ELSE 0 END
    OPTION (RECOMPILE);
    RETURN;
END;
GO

-- F60: the other published versions of the template with a column, not of one month, that this version does not have.
CREATE OR ALTER FUNCTION rpt.fn_VersionsWithMoreColumns (@TemplateVersionId int)
RETURNS TABLE
AS
RETURN
SELECT DISTINCT tv.Id AS TemplateVersionId
  FROM cfg.TemplateVersion AS me
  JOIN cfg.TemplateVersion AS tv ON tv.TemplateId = me.TemplateId AND tv.Id <> me.Id AND tv.Status IN (1, 2) AND tv.WorkflowMode <> 1
  JOIN cfg.SheetDef AS sd ON sd.TemplateVersionId = tv.Id AND sd.IsDeleted = 0
  JOIN cfg.TableDef AS td ON td.SheetDefId = sd.Id AND td.IsDeleted = 0
  JOIN cfg.ColumnDef AS cd ON cd.TableDefId = td.Id AND cd.IsDeleted = 0 AND cd.IsMonthColumn = 0
 WHERE me.Id = @TemplateVersionId
   AND NOT EXISTS (SELECT 1 FROM cfg.SheetDef AS es
                     JOIN cfg.TableDef AS et ON et.SheetDefId = es.Id AND et.Code = td.Code AND et.IsDeleted = 0
                     JOIN cfg.ColumnDef AS ec ON ec.TableDefId = et.Id AND ec.Code = cd.Code AND ec.IsDeleted = 0
                    WHERE es.TemplateVersionId = me.Id AND es.Code = sd.Code AND es.IsDeleted = 0);
GO

-- F60: one column of the list of a table view (",<new line> expression AS [Code]"), empty where @Mark is not. A text that is empty stays so.
CREATE OR ALTER FUNCTION rpt.fn_LateColumnSql (@Text nvarchar(max), @Mark nvarchar(60))
RETURNS nvarchar(max)
AS
BEGIN
    DECLARE @start nvarchar(20) = N',
       ';
    DECLARE @head int = LEN(@start + N'.') - 1, @alias int = LEN(@Text) - CHARINDEX(N'[ SA ', REVERSE(@Text)) - 3;
    RETURN CASE WHEN @Text = N'' THEN N''
                ELSE CONCAT(@start, N'CASE WHEN ', @Mark, N' IS NULL THEN ', SUBSTRING(@Text, @head + 1, @alias - @head - 1), N' END', SUBSTRING(@Text, @alias, 400)) END;
END;
GO

-- ══ Шар СИРИХ даних документів для SSRS ════════════════════════════════════
-- Рішення людини 2026-09-30: «для SSRS ми маємо просто підготувати сирі дані
-- на основі яких він буде формувати звіти сам». Отже тут — лише дані
-- документів як вони є, без агрегацій і без звітної логіки; групує, рахує й
-- фільтрує SSRS. Два види вʼюх:
--   rpt.v_DocumentCells — одна «довга» вʼюха: комірка = рядок, усі шаблони;
--   rpt.v_<Шаблон>_<Аркуш>_<Таблиця>_v<Версія> — «широка» вʼюха на кожну
--     таблицю опублікованої версії шаблону: рядок таблиці = рядок вʼюхи,
--     колонка шаблону = колонка вʼюхи з її КОДОМ (генерує процедура нижче).
--
-- ⚠ Статус подання аркуша (`Status`: 0 Draft, 1 Submitted, 2 Approved,
-- 3 Rejected; немає стану — 0) — КОЛОНКА, а не фільтр: сирі дані віддаються
-- всі, а звіт регулятору обирає `Status = 2` сам. Це свідоме відхилення від
-- «фільтр у вʼюсі» (ФВ-10.11), яке стосувалося зрізів звітності (прибрані P-1124-3, D-609).
--
-- ✎ R-1 (рішення PO 11.11, D-498): гаряча гілка (`doc.*`, IsArchived = 0) UNION ALL архівна (`arc.*`, IsArchived = 1) —
-- лише місяці, що лежать в архіві. ✎ 2026-12-25 (fx-archive-return-cut-off): де лежить місяць, каже rpt.fn_ArchivedMonths, а не
-- наявність таблиць у `doc.*`: під час повернення там лише частина року.
-- Архівна гілка — ДОСЛІВНО гаряча із заміною `doc.CellValue`/`doc.TableRow`/`doc.TableInstance` на `arc.*` (сторож
-- ReportArchiveBranchTests). Колонка IsArchived — останньою.
-- ✎ B138 (B75, D-537): _WorkflowMode — режим погодження версії шаблону РЯДКА (cfg.TemplateVersion.WorkflowMode: 0 SubmitApprove,
-- 1 None - без подання й затвердження), ОСТАННЬОЮ колонкою (колонки лише додаються). Status не змінюється: для версії None
-- він лишається 0, і звіт, що читає всі рядки такої версії, відрізняє її за _WorkflowMode, а не за «Approved».
-- ✎ B138 / B146 (D-536, людина 16.11): _RecalculatedAfterSubmission (tinyint) - 1, якщо аркуш рядка поданий і після подання перерахований
-- (rpt.fn_RecalculatedAfterSubmission вище), інакше 0; ОСТАННЬОЮ колонкою, після _WorkflowMode.
-- area-f-owner-month-once: every value stands once, under the month that owns it (a value common to the year under the first month), so a sum over
-- the year is the number of the year. What lies in another month is on no page and in no report.
-- F13: _AddedAfterApproval - 1: the row of a year page was added after the approval of the first month, and the page leaves this number out of its sums until
-- the month is returned: a number of that month or of no month. In the columns of the other months the row counts, there it is 0, never empty: the ISNULL says so to the server. A table for each month leaves such a row out (rpt.fn_LateRow), here and in the table views; those of a year page have the same column.
CREATE OR ALTER VIEW rpt.v_DocumentCells
AS
SELECT p.Id AS ProjectId, p.Code AS ProjectCode,
       t.Code AS TemplateCode, tv.[Version] AS TemplateVersion,
       d.Id AS DocumentId, d.BusinessKey AS DocumentKey,
       cv.PeriodKey,
       sd.Code AS SheetCode, td.Code AS TableCode,
       r.Id AS RowId, r.RowKey, r.Ordinal AS RowOrdinal,
       cd.Code AS ColumnCode, cd.DataType,
       cv.ValueString, cv.ValueNumeric, cv.ValueDate, cv.ValueBool,
       cv.ValueRegistryEntryId, cv.ValueUnitId, vu.Code AS ValueUnitCode,
       cu.Code AS ColumnUnitCode,
       cv.IsCalculated,
       CAST(COALESCE(a.Status, 0) AS tinyint) AS Status,
       -- ⛔ RS (копії аркушів, людина 03.11): SheetCopyOrdinal — номер у групі (1 — оригінал, 2… — копія); SheetDisplayName —
       -- «<Назва> N»: назва групи (в документі або з шаблону, мова en, інакше код аркуша), з номером лише коли в групі є
       -- копії. Стан подання й дані копії — окремі від оригінала (SheetCopyId на екземплярі й на стані).
       CAST(COALESCE(dsh.CopyOrdinal, 1) AS smallint) AS SheetCopyOrdinal,
       CONCAT(COALESCE(JSON_VALUE(gsn.NameOverride, N'$.en'), JSON_VALUE(CASE WHEN ISJSON(sd.NameL10n) = 1 THEN sd.NameL10n END, N'$.en'), sd.Code),
              CASE WHEN ti.SheetCopyId IS NOT NULL OR COALESCE(gsn.HasCopies, 0) = 1
                   THEN CONCAT(N' ', COALESCE(dsh.CopyOrdinal, 1)) ELSE N'' END) AS SheetDisplayName,
       CAST(0 AS bit) AS IsArchived,
       tv.WorkflowMode AS _WorkflowMode,
       ISNULL(ras.Marked, 0) AS _RecalculatedAfterSubmission,
       rwd.LabelL10n AS RowNameL10n,
       (SELECT rup.RowKey FROM cfg.RowDef AS rup WHERE rup.Id = rwd.ParentRowDefId) AS RowParentKey,
       CASE WHEN rwd.MonthNumber IS NOT NULL OR rwd.ParentRowDefId IS NULL OR rwd.IsDeleted = 1 THEN rwd.MonthNumber
            ELSE (SELECT rmo.MonthNumber FROM rpt.fn_MonthUnder(rwd.ParentRowDefId) AS rmo) END AS RowMonth,
       CAST(CASE WHEN tot.RowDefId IS NOT NULL THEN N'Total'
                 ELSE CASE rwd.RowKind WHEN 0 THEN N'Group' WHEN 1 THEN N'Item' WHEN 2 THEN N'Balance' WHEN 3 THEN N'Note' WHEN 4 THEN N'Header' END END AS nvarchar(10)) AS RowKind,
       COALESCE(own.Names, sd.NameL10n) AS SheetNameL10n,
       CASE WHEN cd.IsMonthColumn = 1 THEN cd.MonthNumber END AS ColumnMonth,
       ck.Kind AS ColumnKind,
       ISNULL(CAST(CASE WHEN tv.Layout = 1 AND ISNULL(a.ApprovedRowMark, 9223372036854775807) < r.Id AND (cd.IsMonthColumn = 0 OR cd.MonthNumber = cv.PeriodKey % 100)
                  AND EXISTS (SELECT 1 FROM rpt.fn_LateRow(0, r.Id, a.ApprovedRowMark, 0, tv.WorkflowMode, ti.SheetCopyId, p.Id, cv.PeriodKey, ti.Id) AS late)
                 THEN 1 ELSE 0 END AS bit), 0) AS _AddedAfterApproval
FROM doc.CellValue          AS cv
JOIN doc.TableRow           AS r  ON r.PeriodKey = cv.PeriodKey AND r.Id = cv.TableRowId AND r.IsDeleted = 0
JOIN doc.TableInstance      AS ti ON ti.PeriodKey = r.PeriodKey AND ti.Id = r.TableInstanceId
JOIN doc.Document           AS d  ON d.Id = ti.DocumentId
JOIN doc.Project            AS p  ON p.Id = d.ProjectId
LEFT JOIN rpt.fn_ArchivedMonths() AS am ON am.ProjectId = d.ProjectId AND am.PeriodKey = ti.PeriodKey
JOIN cfg.ColumnDef          AS cd ON cd.Id = cv.ColumnDefId
JOIN cfg.TableDef           AS td ON td.Id = ti.TableDefId
JOIN cfg.SheetDef           AS sd ON sd.Id = td.SheetDefId
JOIN cfg.TemplateVersion    AS tv ON tv.Id = sd.TemplateVersionId
JOIN cfg.Template           AS t  ON t.Id = tv.TemplateId
LEFT JOIN uom.Unit          AS vu ON vu.Id = cv.ValueUnitId
LEFT JOIN uom.Unit          AS cu ON cu.Id = cd.UnitId
LEFT JOIN wf.ApprovalState  AS a  ON a.DocumentId = d.Id AND a.SheetDefId = sd.Id AND a.PeriodKey = cv.PeriodKey
                                 AND (a.SheetCopyId = ti.SheetCopyId OR (a.SheetCopyId IS NULL AND ti.SheetCopyId IS NULL))
LEFT JOIN rpt.fn_RecalculatedAfterSubmission() AS ras ON ras.ApprovalStateId = a.Id
LEFT JOIN doc.DocumentSheet AS dsh ON dsh.Id = ti.SheetCopyId
-- b30: назва аркуша групи — набором (раз на пару документ × аркуш), а не підзапитом на кожен рядок значення.
LEFT JOIN (SELECT g.DocumentId, g.SheetDefId,
                  MAX(CASE WHEN g.CopyOfId IS NULL AND ISJSON(g.NameOverrideL10n) = 1 THEN g.NameOverrideL10n END) AS NameOverride,
                  MAX(CASE WHEN g.CopyOfId IS NOT NULL THEN 1 ELSE 0 END) AS HasCopies
           FROM doc.DocumentSheet AS g GROUP BY g.DocumentId, g.SheetDefId) AS gsn
       ON gsn.DocumentId = d.Id AND gsn.SheetDefId = sd.Id
LEFT JOIN rpt.fn_OwnSheetNames() AS own ON own.DocumentId = d.Id AND own.SheetDefId = sd.Id
LEFT JOIN cfg.RowDef          AS rwd ON rwd.TableDefId = ti.TableDefId AND rwd.RowKey = r.RowKey
LEFT JOIN rpt.fn_TotalRows() AS tot ON tot.RowDefId = rwd.Id
LEFT JOIN rpt.ColumnKind AS ck ON ck.ColumnDefId = cd.Id
WHERE NOT (tv.Layout = 1 AND CASE WHEN cd.IsMonthColumn = 1 THEN ISNULL(cd.MonthNumber, cv.PeriodKey % 100) ELSE 1 END <> cv.PeriodKey % 100
  AND EXISTS (SELECT 1 FROM rpt.fn_OtherMonthOwns(td.LayoutKind, p.PeriodKind, ti.SheetCopyId, p.Id, cv.PeriodKey, cd.IsMonthColumn, cd.MonthNumber) AS own))
  AND cv.IsEmpty = 0
  AND NOT (ISNULL(a.ApprovedRowMark, 9223372036854775807) < r.Id AND EXISTS (SELECT 1 FROM rpt.fn_LateRow(0, r.Id, a.ApprovedRowMark, tv.Layout, tv.WorkflowMode, ti.SheetCopyId, p.Id, cv.PeriodKey, ti.Id) AS late))
  AND NOT EXISTS (SELECT 1 FROM rpt.fn_LateColumns() AS lc WHERE lc.ApprovalStateId = a.Id AND lc.ColumnDefId = cv.ColumnDefId)
  AND ISNULL(am.PeriodKey, 0) <> ti.PeriodKey
UNION ALL
SELECT p.Id AS ProjectId, p.Code AS ProjectCode,
       t.Code AS TemplateCode, tv.[Version] AS TemplateVersion,
       d.Id AS DocumentId, d.BusinessKey AS DocumentKey,
       cv.PeriodKey,
       sd.Code AS SheetCode, td.Code AS TableCode,
       r.Id AS RowId, r.RowKey, r.Ordinal AS RowOrdinal,
       cd.Code AS ColumnCode, cd.DataType,
       cv.ValueString, cv.ValueNumeric, cv.ValueDate, cv.ValueBool,
       cv.ValueRegistryEntryId, cv.ValueUnitId, vu.Code AS ValueUnitCode,
       cu.Code AS ColumnUnitCode,
       cv.IsCalculated,
       CAST(COALESCE(a.Status, 0) AS tinyint) AS Status,
       -- ⛔ RS (копії аркушів, людина 03.11): SheetCopyOrdinal — номер у групі (1 — оригінал, 2… — копія); SheetDisplayName —
       -- «<Назва> N»: назва групи (в документі або з шаблону, мова en, інакше код аркуша), з номером лише коли в групі є
       -- копії. Стан подання й дані копії — окремі від оригінала (SheetCopyId на екземплярі й на стані).
       CAST(COALESCE(dsh.CopyOrdinal, 1) AS smallint) AS SheetCopyOrdinal,
       CONCAT(COALESCE(JSON_VALUE(gsn.NameOverride, N'$.en'), JSON_VALUE(CASE WHEN ISJSON(sd.NameL10n) = 1 THEN sd.NameL10n END, N'$.en'), sd.Code),
              CASE WHEN ti.SheetCopyId IS NOT NULL OR COALESCE(gsn.HasCopies, 0) = 1
                   THEN CONCAT(N' ', COALESCE(dsh.CopyOrdinal, 1)) ELSE N'' END) AS SheetDisplayName,
       CAST(1 AS bit) AS IsArchived,
       tv.WorkflowMode AS _WorkflowMode,
       ISNULL(ras.Marked, 0) AS _RecalculatedAfterSubmission,
       rwd.LabelL10n AS RowNameL10n,
       (SELECT rup.RowKey FROM cfg.RowDef AS rup WHERE rup.Id = rwd.ParentRowDefId) AS RowParentKey,
       CASE WHEN rwd.MonthNumber IS NOT NULL OR rwd.ParentRowDefId IS NULL OR rwd.IsDeleted = 1 THEN rwd.MonthNumber
            ELSE (SELECT rmo.MonthNumber FROM rpt.fn_MonthUnder(rwd.ParentRowDefId) AS rmo) END AS RowMonth,
       CAST(CASE WHEN tot.RowDefId IS NOT NULL THEN N'Total'
                 ELSE CASE rwd.RowKind WHEN 0 THEN N'Group' WHEN 1 THEN N'Item' WHEN 2 THEN N'Balance' WHEN 3 THEN N'Note' WHEN 4 THEN N'Header' END END AS nvarchar(10)) AS RowKind,
       COALESCE(own.Names, sd.NameL10n) AS SheetNameL10n,
       CASE WHEN cd.IsMonthColumn = 1 THEN cd.MonthNumber END AS ColumnMonth,
       ck.Kind AS ColumnKind,
       ISNULL(CAST(CASE WHEN tv.Layout = 1 AND ISNULL(a.ApprovedRowMark, 9223372036854775807) < r.Id AND (cd.IsMonthColumn = 0 OR cd.MonthNumber = cv.PeriodKey % 100)
                  AND EXISTS (SELECT 1 FROM rpt.fn_LateRow(1, r.Id, a.ApprovedRowMark, 0, tv.WorkflowMode, ti.SheetCopyId, p.Id, cv.PeriodKey, ti.Id) AS late)
                 THEN 1 ELSE 0 END AS bit), 0) AS _AddedAfterApproval
FROM arc.CellValue          AS cv
JOIN arc.TableRow           AS r  ON r.PeriodKey = cv.PeriodKey AND r.Id = cv.TableRowId AND r.IsDeleted = 0
JOIN arc.TableInstance      AS ti ON ti.PeriodKey = r.PeriodKey AND ti.Id = r.TableInstanceId
JOIN doc.Document           AS d  ON d.Id = ti.DocumentId
JOIN doc.Project            AS p  ON p.Id = d.ProjectId
LEFT JOIN rpt.fn_ArchivedMonths() AS am ON am.ProjectId = d.ProjectId AND am.PeriodKey = ti.PeriodKey
JOIN cfg.ColumnDef          AS cd ON cd.Id = cv.ColumnDefId
JOIN cfg.TableDef           AS td ON td.Id = ti.TableDefId
JOIN cfg.SheetDef           AS sd ON sd.Id = td.SheetDefId
JOIN cfg.TemplateVersion    AS tv ON tv.Id = sd.TemplateVersionId
JOIN cfg.Template           AS t  ON t.Id = tv.TemplateId
LEFT JOIN uom.Unit          AS vu ON vu.Id = cv.ValueUnitId
LEFT JOIN uom.Unit          AS cu ON cu.Id = cd.UnitId
LEFT JOIN wf.ApprovalState  AS a  ON a.DocumentId = d.Id AND a.SheetDefId = sd.Id AND a.PeriodKey = cv.PeriodKey
                                 AND (a.SheetCopyId = ti.SheetCopyId OR (a.SheetCopyId IS NULL AND ti.SheetCopyId IS NULL))
LEFT JOIN rpt.fn_RecalculatedAfterSubmission() AS ras ON ras.ApprovalStateId = a.Id
LEFT JOIN doc.DocumentSheet AS dsh ON dsh.Id = ti.SheetCopyId
-- b30: назва аркуша групи — набором (раз на пару документ × аркуш), а не підзапитом на кожен рядок значення.
LEFT JOIN (SELECT g.DocumentId, g.SheetDefId,
                  MAX(CASE WHEN g.CopyOfId IS NULL AND ISJSON(g.NameOverrideL10n) = 1 THEN g.NameOverrideL10n END) AS NameOverride,
                  MAX(CASE WHEN g.CopyOfId IS NOT NULL THEN 1 ELSE 0 END) AS HasCopies
           FROM doc.DocumentSheet AS g GROUP BY g.DocumentId, g.SheetDefId) AS gsn
       ON gsn.DocumentId = d.Id AND gsn.SheetDefId = sd.Id
LEFT JOIN rpt.fn_OwnSheetNames() AS own ON own.DocumentId = d.Id AND own.SheetDefId = sd.Id
LEFT JOIN cfg.RowDef          AS rwd ON rwd.TableDefId = ti.TableDefId AND rwd.RowKey = r.RowKey
LEFT JOIN rpt.fn_TotalRows() AS tot ON tot.RowDefId = rwd.Id
LEFT JOIN rpt.ColumnKind AS ck ON ck.ColumnDefId = cd.Id
WHERE NOT (tv.Layout = 1 AND CASE WHEN cd.IsMonthColumn = 1 THEN ISNULL(cd.MonthNumber, cv.PeriodKey % 100) ELSE 1 END <> cv.PeriodKey % 100
  AND EXISTS (SELECT 1 FROM rpt.fn_OtherMonthOwns(td.LayoutKind, p.PeriodKind, ti.SheetCopyId, p.Id, cv.PeriodKey, cd.IsMonthColumn, cd.MonthNumber) AS own))
  AND cv.IsEmpty = 0
  AND NOT (ISNULL(a.ApprovedRowMark, 9223372036854775807) < r.Id AND EXISTS (SELECT 1 FROM rpt.fn_LateRow(1, r.Id, a.ApprovedRowMark, tv.Layout, tv.WorkflowMode, ti.SheetCopyId, p.Id, cv.PeriodKey, ti.Id) AS late))
  AND NOT EXISTS (SELECT 1 FROM rpt.fn_LateColumns() AS lc WHERE lc.ApprovalStateId = a.Id AND lc.ColumnDefId = cv.ColumnDefId)
  AND am.PeriodKey = ti.PeriodKey
UNION ALL
-- F60: the values of a year whose first month was approved without the column, under the month that has it (rpt.fn_LateYearValues).
SELECT p.Id AS ProjectId, p.Code AS ProjectCode,
       t.Code AS TemplateCode, tv.[Version] AS TemplateVersion,
       d.Id AS DocumentId, d.BusinessKey AS DocumentKey,
       cv.ShownIn,
       sd.Code AS SheetCode, td.Code AS TableCode,
       cv.RowId, cv.RowKey, cv.Ordinal,
       cd.Code AS ColumnCode, cd.DataType,
       cv.ValueString, cv.ValueNumeric, cv.ValueDate, cv.ValueBool,
       cv.ValueRegistryEntryId, cv.ValueUnitId, vu.Code AS ValueUnitCode,
       cu.Code AS ColumnUnitCode,
       cv.IsCalculated,
       CAST(COALESCE(a.Status, 0) AS tinyint) AS Status,
       CAST(1 AS smallint) AS SheetCopyOrdinal,
       CONCAT(COALESCE(JSON_VALUE(gsn.NameOverride, N'$.en'), JSON_VALUE(CASE WHEN ISJSON(sd.NameL10n) = 1 THEN sd.NameL10n END, N'$.en'), sd.Code),
              CASE WHEN gsn.HasCopies = 1 THEN N' 1' ELSE N'' END) AS SheetDisplayName,
       cv.IsArchived,
       tv.WorkflowMode AS _WorkflowMode,
       ISNULL(ras.Marked, 0) AS _RecalculatedAfterSubmission,
       rwd.LabelL10n AS RowNameL10n,
       (SELECT rup.RowKey FROM cfg.RowDef AS rup WHERE rup.Id = rwd.ParentRowDefId) AS RowParentKey,
       CASE WHEN rwd.MonthNumber IS NOT NULL OR rwd.ParentRowDefId IS NULL OR rwd.IsDeleted = 1 THEN rwd.MonthNumber
            ELSE (SELECT rmo.MonthNumber FROM rpt.fn_MonthUnder(rwd.ParentRowDefId) AS rmo) END AS RowMonth,
       CAST(CASE WHEN tot.RowDefId IS NOT NULL THEN N'Total'
                 ELSE CASE rwd.RowKind WHEN 0 THEN N'Group' WHEN 1 THEN N'Item' WHEN 2 THEN N'Balance' WHEN 3 THEN N'Note' WHEN 4 THEN N'Header' END END AS nvarchar(10)) AS RowKind,
       COALESCE(own.Names, sd.NameL10n) AS SheetNameL10n,
       CASE WHEN cd.IsMonthColumn = 1 THEN cd.MonthNumber END AS ColumnMonth,
       ck.Kind AS ColumnKind,
       ISNULL(CAST(CASE WHEN EXISTS (SELECT 1 FROM wf.ApprovalState AS fa   -- the row lies in the first month, and its approval says if the row is late
                              CROSS APPLY rpt.fn_LateRow(cv.IsArchived, cv.RowId, fa.ApprovedRowMark, 0, tv.WorkflowMode, NULL, p.Id, cv.PeriodKey, cv.TableInstanceId) AS late
                              WHERE fa.DocumentId = d.Id AND fa.SheetDefId = sd.Id AND fa.PeriodKey = cv.PeriodKey AND fa.SheetCopyId IS NULL)
                 THEN 1 ELSE 0 END AS bit), 0) AS _AddedAfterApproval
FROM rpt.fn_LateYearCells() AS cv
JOIN doc.Document           AS d  ON d.Id = cv.DocumentId
JOIN doc.Project            AS p  ON p.Id = cv.ProjectId
JOIN cfg.ColumnDef          AS cd ON cd.Id = cv.ColumnDefId
JOIN cfg.TableDef           AS td ON td.Id = cv.TableDefId
JOIN cfg.SheetDef           AS sd ON sd.Id = td.SheetDefId
JOIN cfg.TemplateVersion    AS tv ON tv.Id = sd.TemplateVersionId
JOIN cfg.Template           AS t  ON t.Id = tv.TemplateId
LEFT JOIN uom.Unit          AS vu ON vu.Id = cv.ValueUnitId
LEFT JOIN uom.Unit          AS cu ON cu.Id = cd.UnitId
LEFT JOIN wf.ApprovalState  AS a  ON a.DocumentId = d.Id AND a.SheetDefId = sd.Id AND a.PeriodKey = cv.ShownIn AND a.SheetCopyId IS NULL
LEFT JOIN rpt.fn_RecalculatedAfterSubmission() AS ras ON ras.ApprovalStateId = a.Id
LEFT JOIN (SELECT g.DocumentId, g.SheetDefId,
                  MAX(CASE WHEN g.CopyOfId IS NULL AND ISJSON(g.NameOverrideL10n) = 1 THEN g.NameOverrideL10n END) AS NameOverride,
                  MAX(CASE WHEN g.CopyOfId IS NOT NULL THEN 1 ELSE 0 END) AS HasCopies
           FROM doc.DocumentSheet AS g GROUP BY g.DocumentId, g.SheetDefId) AS gsn
       ON gsn.DocumentId = d.Id AND gsn.SheetDefId = sd.Id
LEFT JOIN rpt.fn_OwnSheetNames() AS own ON own.DocumentId = d.Id AND own.SheetDefId = sd.Id
LEFT JOIN cfg.RowDef          AS rwd ON rwd.TableDefId = cv.TableDefId AND rwd.RowKey = cv.RowKey
LEFT JOIN rpt.fn_TotalRows() AS tot ON tot.RowDefId = rwd.Id
LEFT JOIN rpt.ColumnKind AS ck ON ck.ColumnDefId = cd.Id;
GO

-- Q-17.slotmap (P3, ON <= 1,2x OFF): READ MODEL слотів вʼюх із маршрутизацією місяців (@MonthRouting = 1). Рядок = (вʼюха,
-- ColumnDefId, слот n колонки вʼюхи, Mo): Mo NULL - колонка НЕ маршрутизується (власна комірка), 0 - введена не-місячна
-- (власник - якір року), 1..12 - місячна (власник - екземпляр цього місяця). Id у кількох кодах (аліаси cfg.ColumnRename)
-- = кілька рядків, кожен у своєму слоті. Таблицю веде ЛИШЕ генератор (обидві процедури нижче, EXECUTE AS OWNER), у тій самій
-- транзакції, що й ALTER VIEW; вʼюхи ON читають її замість inline-мапи VALUES і замість IN-списків/CASE за ColumnDefId
-- (умовна агрегація за слотом m.Slot, apply sc і похідна fam - лише по рядках мапи з Mo IS NOT NULL). Вʼюхи OFF її НЕ читають
-- (текст OFF байт-у-байт як раніше), а їхні рядки генератор прибирає. Індекс - кластерний ключ (ViewName, ColumnDefId, Slot):
-- seek по (вʼюха, колонка комірки) з apply на рядок і діапазон вʼюхи для хеш-зʼєднання fam.
IF OBJECT_ID(N'rpt.ViewSlot', N'U') IS NULL
    CREATE TABLE rpt.ViewSlot (
        ViewName    sysname NOT NULL,
        ColumnDefId int     NOT NULL,
        Slot        int     NOT NULL,
        Mo          int     NULL,
        Scope       int     NOT NULL CONSTRAINT DF_ViewSlot_Scope DEFAULT 0,
        CONSTRAINT PK_ViewSlot PRIMARY KEY CLUSTERED (ViewName, ColumnDefId, Slot, Scope));
GO

-- B129 (D-534): Scope - скоуп перейменувань стабільної вʼюхи (0 - для всіх проєктів: власний код і застарілі глобальні пари;
-- 1..k - Id-аліаси, що діють лише для проєктів цього скоупу, cfg.ColumnRenameProject). Вʼюхи _vN і вʼюхи без проєктних
-- аліасів мають лише 0. Оновлення наявної бази: колонка й ключ - ідемпотентно.
IF COL_LENGTH(N'rpt.ViewSlot', N'Scope') IS NULL
    ALTER TABLE rpt.ViewSlot ADD Scope int NOT NULL CONSTRAINT DF_ViewSlot_Scope DEFAULT 0;
GO
-- ⛔ B129 F13 Z1: заміна ключа - ОДНА транзакція (XACT_ABORT): збій ADD відкочує DROP, таблиця не лишається без ключа; DROP - лише
-- наявного ключа (база після часткового прогону без PK_ViewSlot теж оновлюється).
IF NOT EXISTS (SELECT 1 FROM sys.indexes AS i
                 JOIN sys.index_columns AS ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
                WHERE i.object_id = OBJECT_ID(N'rpt.ViewSlot') AND i.name = N'PK_ViewSlot'
                  AND COL_NAME(ic.object_id, ic.column_id) = N'Scope')
BEGIN
    SET XACT_ABORT ON;
    BEGIN TRANSACTION;
    IF EXISTS (SELECT 1 FROM sys.key_constraints WHERE parent_object_id = OBJECT_ID(N'rpt.ViewSlot') AND name = N'PK_ViewSlot')
        ALTER TABLE rpt.ViewSlot DROP CONSTRAINT PK_ViewSlot;
    ALTER TABLE rpt.ViewSlot ADD CONSTRAINT PK_ViewSlot PRIMARY KEY CLUSTERED (ViewName, ColumnDefId, Slot, Scope);
    COMMIT TRANSACTION;
END
GO

-- ⛔ B129 F13 Z2: скоуп перейменувань проєкту в шаблоні (0 - рядка немає). Вʼюхи читають скоуп рядка ЗВІДСИ, а не з літеральних
-- переліків проєктів: текст вʼюхи залежить лише від скоупів і колонок, а нова прив'язка проєкту з наявним набором пар - лише рядок
-- тут, без ALTER VIEW. Веде ЛИШЕ rpt.usp_GenerateStableViews (з версією, під замком шаблону B126, у тій самій транзакції, що й вʼюхи).
IF OBJECT_ID(N'rpt.ViewProjectScope', N'U') IS NULL
    CREATE TABLE rpt.ViewProjectScope (
        TemplateId int NOT NULL,
        ProjectId  int NOT NULL,
        Scope      int NOT NULL,
        CONSTRAINT PK_ViewProjectScope PRIMARY KEY CLUSTERED (TemplateId, ProjectId));
GO

-- ⛔ B129 F13 D1: СТАБІЛЬНИЙ номер скоупу - за підписом набору пар (SHA2 переліку пар). Новий підпис - наступний вільний номер
-- шаблону; номери не перевикористовуються й не перенумеровуються. Інакше новий набір пар перенумеровував би скоупи, а вʼюха групи,
-- яку виклик пропускає (50422 / 50409, коміт до THROW), лишалася б зі старим текстом при нових номерах у rpt.ViewProjectScope -
-- проєкт бачив би аліаси чужого набору. Зі стабільним номером старий текст для номера s означає той самий набір пар.
IF OBJECT_ID(N'rpt.ViewScopeSig', N'U') IS NULL
    CREATE TABLE rpt.ViewScopeSig (
        TemplateId int            NOT NULL,
        Sig        varbinary(32)  NOT NULL,
        Scope      int            NOT NULL,
        CONSTRAINT PK_ViewScopeSig PRIMARY KEY CLUSTERED (TemplateId, Sig),
        CONSTRAINT UQ_ViewScopeSig_Scope UNIQUE (TemplateId, Scope));
GO

-- perf-report-views-job-blocks-recalc (RECALC-SQL-PROFILE-1219 S6): view input fingerprint PER VERSION (Kind 'V', Id = template version:
-- its _vN views) and PER TEMPLATE (Kind 'S', Id = template: its stable views) after the last successful generation (rpt.fn_ViewsFingerprintOf).
-- The "all templates, only changed" run (startup, ReportViewsJob) skips versions and templates whose fingerprint did not change and
-- whose views exist: one changed template no longer regenerates all. Written ONLY by the generators (EXECUTE AS OWNER): no GRANT needed.
-- ViewsSig: object_id + modify_date of every view (and its _m view) at the moment the row was written. A view written by anything
-- else (an older generator after a rollback, a manual ALTER VIEW, a DBA) changes it, so that version/template is regenerated,
-- not skipped. The table is KEPT by this script: it was dropped on every run, so every update built all views again (minutes, on a
-- large database) although nothing had changed. Another generator is still seen without that: the texts of the generators are part of
-- the fingerprint. To build everything on purpose: EXEC the generators without @OnlyIfChanged.
-- Kind 'T' (Id = the smallest table of a stable view): done in a run of the template that is not finished yet; removed when it is. Kind 'W' (Id = template): the run that writes it now.
IF OBJECT_ID(N'rpt.ViewFingerprint', N'U') IS NULL
CREATE TABLE rpt.ViewFingerprint (
    Kind        char(1)     NOT NULL,
    Id          int         NOT NULL,
    Fingerprint varchar(64) NOT NULL,
    ViewsSig    varchar(64) NOT NULL,
    CONSTRAINT PK_ViewFingerprint PRIMARY KEY CLUSTERED (Kind, Id));
GO

-- ✎ project-window етап 7, §10.4 (P5): ДЖЕРЕЛА гілки згенерованої вʼюхи. Генератори (обидві процедури нижче) пишуть фрагмент
-- обчислень із підстановками, а не з іменами таблиць: {CR} результати, {RUN} прогони, {BND} прив'язки; {BPKbb} / {BPKb} - умова
-- «прив'язка ПЕРІОДУ екземпляра» (ti) для псевдонімів bb / b; {BPKcol} / {BPKoi} - те саме для похідної b власників (orv:
-- колонка PeriodKey і умова з'єднання з oi). @Archive = 0 (гаряча гілка) - рівно колишній текст (calc.* / cfg.*, умови порожні),
-- тож гарячий текст вʼюх байт-у-байт той самий. @Archive = 1 (архівна гілка) - «чинні джерела» arc.v_Calc*Eff (знімок періоду з
-- маркером, інакше живі, 12-archive-tables.sql) з умовою періоду, і doc.TableInstance / doc.TableRow / doc.CellValue -> arc.*
-- (без підказки FORCESEEK: на кластерному columnstore arc.CellValue вона - помилка). Решта doc.* (Document, Project, Period,
-- DocumentSheet), wf.*, cfg.*, rpt.ViewSlot не архівуються. Умову «екземпляра немає в doc.*» генератор дописує ПІСЛЯ заміни.
-- R4: {BND} holds the present bindings (SetId = 0) next to the sets of approved sheets; the text built around it takes, per sheet
-- month, the set of the approval or the present ones. A set has no month: PeriodKey 0 in the archive source.
-- Текст функції входить у відбиток (rpt.fn_ViewsFingerprint). Лише перетворює рядок; кличуть генератори (EXECUTE AS OWNER).
CREATE OR ALTER FUNCTION rpt.fn_ViewBranchSources (@Text nvarchar(max), @Archive bit)
RETURNS nvarchar(max)
AS
BEGIN
    -- Binary comparison: the marks are of one case. By the rules of the database the same replacements took ten times as long (template of 86 tables: 10 s, not 1).
    -- A hint goes only where the source is another one in the archive: dic.RegistryEntry and uom.Unit (rpt.fn_NameColumnsSql) keep theirs.
    IF @Archive = 1
        RETURN REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(@Text COLLATE Latin1_General_BIN2,
                   N' WITH (FORCESEEK (1 (PeriodKey, TableRowId)))', N''),
                   N' AS ow WITH (FORCESEEK)', N' AS ow'),
                   N'rpt.fn_LateRow(0,', N'rpt.fn_LateRow(1,'),
                   N'doc.TableInstance', N'arc.TableInstance'),
                   N'doc.TableRow', N'arc.TableRow'),
                   N'doc.CellValue', N'arc.CellValue'),
                   N'{CR}', N'arc.v_CalcResultEff'),
                   N'{RUN}', N'arc.v_CalcRunEff'),
                   N'{BND}', N'arc.v_ResultBindingEff'),
                   N'{BPKbb}', N' AND bb.PeriodKey = CASE WHEN bb.SetId = 0 THEN ti.PeriodKey ELSE 0 END'),
                   N'{BPKb}', N' AND b.PeriodKey = CASE WHEN b.SetId = 0 THEN ti.PeriodKey ELSE 0 END'),
                   N'{BPKcol}', N', bb.PeriodKey'),
                   N'{BPKoi}', N' AND b.PeriodKey = CASE WHEN b.SetId = 0 THEN oi.PeriodKey ELSE 0 END');
    RETURN REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(@Text COLLATE Latin1_General_BIN2,
               N'{CR}', N'calc.CalculationResult'),
               N'{RUN}', N'calc.CalculationRun'),
               N'{BND}', N'cfg.v_ResultBinding'),
               N'{BPKbb}', N''),
               N'{BPKb}', N''),
               N'{BPKcol}', N''),
               N'{BPKoi}', N'');
END;
GO

-- The numbers of the owner months (orv in both generators) when a binding of the table has a condition (MatchJson). The grid judges the
-- condition on the row as it shows it: a month column from the instance of its month, every other column from the first period of the year.
-- So the answer does not depend on the month looked at, and it is found ONCE per row and condition as a set: cm = how many pairs of the
-- condition (H = hash of its text) the row satisfies. A binding applies if all its pairs do (b.N; -1 = broken text, never).
-- @Part: N = the columns N and H of a binding (alias bb); JOIN = the set cm; WHERE = the test. @Tables, @Columns - lists of ids.
CREATE OR ALTER FUNCTION rpt.fn_OwnerConditionSql (@Part varchar(8), @Tables nvarchar(max), @Columns nvarchar(max))
RETURNS nvarchar(max)
AS
BEGIN
    IF @Part = 'N'
        RETURN N',
                                                                       CASE WHEN ISJSON(bb.MatchJson) = 1 AND LEFT(LTRIM(bb.MatchJson), 1) = N''{''
                                                                            THEN (SELECT COUNT(*) FROM OPENJSON(CASE WHEN ISJSON(bb.MatchJson) = 1 THEN bb.MatchJson ELSE N''{}'' END)) ELSE -1 END AS N,
                                                                       HASHBYTES(''SHA2_256'', bb.MatchJson) AS H';
    IF @Part = 'WHERE'
        RETURN N' AND (b.N = 0 OR cm.N = b.N)';
    RETURN CONCAT(CAST(N'' AS nvarchar(max)), N'
                                                          LEFT JOIN (SELECT mi.DocumentId, mi.PeriodKey / 100 AS Yr, mi.TableDefId, mr.RowKey, mk.H, COUNT(*) AS N
                                                                       FROM doc.TableInstance AS mi
                                                                       JOIN doc.Document AS md ON md.Id = mi.DocumentId
                                                                       LEFT JOIN (SELECT ProjectId, PeriodKey / 100 AS Yr, MIN(PeriodKey) AS AnchorKey
                                                                                    FROM doc.Period GROUP BY ProjectId, PeriodKey / 100) AS ma
                                                                              ON ma.ProjectId = md.ProjectId AND ma.Yr = mi.PeriodKey / 100
                                                                       JOIN (SELECT mc.Id, mc.TableDefId, CASE WHEN mc.IsMonthColumn = 1 THEN mc.MonthNumber ELSE 0 END AS Mo,
                                                                                    HASHBYTES(''SHA2_256'', mt.MatchJson) AS H,
                                                                                    CASE WHEN j.[type] = 3 THEN CASE j.[value] WHEN N''true'' THEN N''True'' ELSE N''False'' END ELSE j.[value] END AS Val
                                                                               FROM (SELECT DISTINCT mb.MatchJson COLLATE Latin1_General_BIN2 AS MatchJson
                                                                                       FROM {BND} AS mb
                                                                                      WHERE mb.IsActive = 1 AND mb.TableDefId IN (', @Tables, N') AND mb.ColumnDefId IN (', @Columns, N')
                                                                                        AND REPLACE(mb.MatchJson, CHAR(32), N'''') <> N''{}'') AS mt
                                                                              CROSS APPLY OPENJSON(CASE WHEN ISJSON(mt.MatchJson) = 1 THEN mt.MatchJson ELSE N''{}'' END) AS j
                                                                               JOIN cfg.ColumnDef AS mc ON mc.TableDefId IN (', @Tables, N')
                                                                                    AND CAST(mc.Id AS nvarchar(20)) = j.[key] COLLATE Latin1_General_BIN2) AS mk
                                                                         ON mk.TableDefId = mi.TableDefId
                                                                        AND ((mk.Mo > 0 AND mi.PeriodKey % 100 = mk.Mo) OR (mk.Mo = 0 AND mi.PeriodKey = ma.AnchorKey))
                                                                       JOIN doc.TableRow AS mr ON mr.PeriodKey = mi.PeriodKey AND mr.TableInstanceId = mi.Id AND mr.IsDeleted = 0
                                                                       JOIN doc.CellValue AS m ON m.PeriodKey = mr.PeriodKey AND m.TableRowId = mr.Id AND m.ColumnDefId = mk.Id
                                                                        AND COALESCE(m.ValueString, CONVERT(nvarchar(64), m.ValueNumeric), CONVERT(nvarchar(20), m.ValueRegistryEntryId),
                                                                                     CASE m.ValueBool WHEN 1 THEN N''True'' WHEN 0 THEN N''False'' END) COLLATE Latin1_General_BIN2 = mk.Val COLLATE Latin1_General_BIN2
                                                                      WHERE mi.TableDefId IN (', @Tables, N') AND mi.SheetCopyId IS NULL
                                                                      GROUP BY mi.DocumentId, mi.PeriodKey / 100, mi.TableDefId, mr.RowKey, mk.H) AS cm
                                                                 ON cm.DocumentId = od.Id AND cm.Yr = oi.PeriodKey / 100 AND cm.TableDefId = oi.TableDefId
                                                                AND cm.RowKey = cr.SourceRowKey AND cm.H = b.H');
END;
GO

-- AN-155d: відбиток УСІХ входів, від яких залежить текст вʼюх rpt.v_*_vN та стабільних (обидві процедури нижче):
--   * @MonthRouting і (D-474) cfg.TemplateVersion.Layout та (B138) WorkflowMode кожної опублікованої версії;
--   * визначення самих процедур і цієї функції (правка 05-rpt-views.sql => інший відбиток => перегенерація);
--   * NOT the last EF migration: the texts are built from cfg and the inputs listed here only, and a view with an equal text was not
--     altered after a migration either, so it cost a full generation and changed nothing;
--   * опубліковані/застарілі версії (Status 1,2): cfg.Template(Code), cfg.TemplateVersion(Id, TemplateId, Version);
--   * їхні cfg.SheetDef(Id, Code, англ. назва NameL10n, IsDeleted=0), cfg.TableDef(Id, Code, LayoutKind, IsDeleted=0),
--     cfg.ColumnDef(Id, Code, DataType, IsMonthColumn, MonthNumber, IsDeleted=0);
--   * cfg.ColumnRename(From, To, IsLegacyGlobal) і cfg.ColumnRenameProject(From, To, ProjectId) (аліаси стабільних вʼюх, B129);
--   * по таблицях — чи є активна прив'язка cfg.CalculationBinding з предикатом MatchJson (змінює форму вʼюхи; решта прив'язки
--     читається під час запиту).
-- Чернетки (Status 0) у відбиток не входять: вʼюх вони не дають. Функція лише читає; викликається процедурами (EXECUTE AS OWNER).
CREATE OR ALTER FUNCTION rpt.fn_ViewsFingerprint (@MonthRouting bit)
RETURNS varchar(64)
AS
BEGIN
    DECLARE @s nvarchar(max) = CONCAT(
        N'mr=', CAST(COALESCE(@MonthRouting, 0) AS int),
        N';defs=', CONVERT(varchar(64), HASHBYTES('SHA2_256', CONCAT(
            COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.usp_GenerateTemplateViews')), N''), N'|',
            COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.usp_GenerateStableViews')), N''), N'|',
            COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_ViewsFingerprint')), N''),
            -- ✎ D-573: генератор вʼюх «місяць - рядок» (_m) теж входить: зміна його тексту => перегенерація.
            N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.usp_GenerateMonthView')), N''),
            -- ✎ P5: джерела гарячої й архівної гілок.
            N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_ViewBranchSources')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_YearTables')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_ColumnsAddedLater')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_ColumnsAddedLaterOf')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_LateColumnSql')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_RowColumnsSql')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_NameColumnsSql')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_NamesLeftOut')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_NamesLeftOutLine')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_LinkNameSql')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_OwnerConditionSql')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_ViewRowBytes')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_ViewBlockPack')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_ViewBlockRefs')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_ViewBlockLists')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_BlockViewName')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_MonthFamilies')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_MonthNames')), N''))), 2),
        -- D-474: розкладка версії (Layout = 1 - маршрутизація місяців лише для неї) входить у відбиток: зміна => перегенерація.
        -- B138: режим погодження версії (_WorkflowMode - літерал у тексті вʼюх) теж входить у відбиток.
        N';lg=', CAST((SELECT l.Language AS c, l.Ordinal AS o, l.IsActive AS a, l.DefaultLanguage AS d FROM rpt.fn_Languages() AS l ORDER BY l.Language FOR XML RAW(N'r'), TYPE) AS nvarchar(max)),   -- F170: the names in every language
        N';tpl=', CAST((SELECT t.Id AS i, t.Code AS c, tv.Id AS v, tv.[Version] AS n, tv.Layout AS l, tv.WorkflowMode AS w
                          FROM cfg.TemplateVersion AS tv JOIN cfg.Template AS t ON t.Id = tv.TemplateId
                         WHERE tv.Status IN (1, 2) ORDER BY tv.Id FOR XML RAW(N'r'), TYPE) AS nvarchar(max)),
        N';sh=', CAST((SELECT sd.Id AS i, sd.TemplateVersionId AS v, sd.Code AS c, sd.NameL10n AS e
                         FROM cfg.SheetDef AS sd JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId
                        WHERE tv.Status IN (1, 2) AND sd.IsDeleted = 0 ORDER BY sd.Id FOR XML RAW(N'r'), TYPE) AS nvarchar(max)),
        N';tb=', CAST((SELECT td.Id AS i, td.SheetDefId AS s, td.Code AS c, td.LayoutKind AS l,
                                     CASE WHEN EXISTS (SELECT 1 FROM cfg.RowDef AS mr WHERE mr.TableDefId = td.Id AND mr.MonthNumber IS NOT NULL AND mr.IsDeleted = 0) THEN 1 END AS r
                         FROM cfg.TableDef AS td JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
                         JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId
                        WHERE tv.Status IN (1, 2) AND sd.IsDeleted = 0 AND td.IsDeleted = 0 ORDER BY td.Id FOR XML RAW(N'r'), TYPE) AS nvarchar(max)),
        N';co=', CAST((SELECT cd.Id AS i, cd.TableDefId AS t, cd.Code AS c, cd.DataType AS d, cd.IsMonthColumn AS m, cd.MonthNumber AS n,
                                     cd.HeaderGroupId AS g, cd.Ordinal AS o, cd.UnitId AS u
                         FROM cfg.ColumnDef AS cd JOIN cfg.TableDef AS td ON td.Id = cd.TableDefId
                         JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
                         JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId
                        WHERE tv.Status IN (1, 2) AND sd.IsDeleted = 0 AND td.IsDeleted = 0 AND cd.IsDeleted = 0
                        ORDER BY cd.Id FOR XML RAW(N'r'), TYPE) AS nvarchar(max)),
        -- The names of the rows bring the columns _RowName_*. A sum, not the languages: to find those in 20,000 names took 0.5 s every time.
        N';la=', CAST((SELECT td.Id AS t, SUM(CAST(BINARY_CHECKSUM(l.RowKey, l.LabelL10n) AS bigint)) AS w
                         FROM cfg.TableDef AS td JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
                         JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId
                         JOIN cfg.RowDef AS l ON l.TableDefId = td.Id
                        WHERE tv.Status IN (1, 2) AND sd.IsDeleted = 0 AND td.IsDeleted = 0 GROUP BY td.Id ORDER BY td.Id FOR XML RAW(N'r'), TYPE) AS nvarchar(max)),
        -- The names of the months in _mm (rpt.fn_MonthFamilies).
        N';al=', CAST((SELECT l.TableDefId AS t, l.ColumnDefId AS c, l.MonthNumber AS m, l.Alias AS a
                         FROM cfg.MonthInputAlias AS l ORDER BY l.TableDefId, l.ColumnDefId, l.MonthNumber, l.Alias FOR XML RAW(N'r'), TYPE) AS nvarchar(max)),
        N';rn=', CAST((SELECT r.FromColumnDefId AS f, r.ToColumnDefId AS t, r.IsLegacyGlobal AS g
                         FROM cfg.ColumnRename AS r ORDER BY r.FromColumnDefId, r.ToColumnDefId FOR XML RAW(N'r'), TYPE) AS nvarchar(max)),
        N';rp=', CAST((SELECT b.FromColumnDefId AS f, b.ToColumnDefId AS t, b.ProjectId AS p
                         FROM cfg.ColumnRenameProject AS b JOIN doc.Project AS pr ON pr.Id = b.ProjectId   -- as the generator reads it
                        ORDER BY b.FromColumnDefId, b.ToColumnDefId, b.ProjectId
                         FOR XML RAW(N'r'), TYPE) AS nvarchar(max)),
        -- ✎ P5: і прив'язки знімка заархівованих періодів (архівна гілка читає їх, форма rv - за об'єднанням).
        N';bp=', CAST((SELECT u.TableDefId AS t
                         FROM (SELECT cb.TableDefId FROM cfg.CalculationBinding AS cb
                                WHERE cb.IsActive = 1 AND REPLACE(cb.MatchJson, CHAR(32), N'') <> N'{}'
                               UNION
                               SELECT sb.TableDefId FROM arc.CalcSnapshotBinding AS sb
                                WHERE sb.IsActive = 1 AND REPLACE(sb.MatchJson, CHAR(32), N'') <> N'{}'
                                  AND EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS sm WHERE sm.PeriodKey = sb.PeriodKey)
                               UNION
                               -- R4: and the bindings approved sheets hold.
                               SELECT f.TableDefId FROM cfg.ApprovedBindingSetItem AS f
                                WHERE REPLACE(f.MatchJson, CHAR(32), N'') <> N'{}') AS u
                        ORDER BY u.TableDefId FOR XML RAW(N'r'), TYPE) AS nvarchar(max)));
    RETURN CONVERT(varchar(64), HASHBYTES('SHA2_256', @s), 2);
END;
GO

-- perf-report-views-job-blocks-recalc: view input fingerprint per VERSION ('V') and per TEMPLATE ('S'), set-based, one query. The shared
-- part is as in rpt.fn_ViewsFingerprint (flag, generator procedure/function texts, renames and their projects -
-- conservatively for all); the version part is its template (code, version, layout, workflow mode), sheets, tables, columns
-- and tables with an active predicate binding (live or of an archived period snapshot); the template part is the parts of all its
-- published/obsolete versions. Drafts are excluded. Read-only; called by the generators (EXECUTE AS OWNER).
-- A function with a body: as one query the server worked the versions out twice, for 'V' and for 'S', and the late columns again for each version.
-- A database that already has it as one query loses it first, CREATE OR ALTER cannot change the kind of a function.
IF OBJECT_ID(N'rpt.fn_ViewsFingerprintOf', N'IF') IS NOT NULL
    DROP FUNCTION rpt.fn_ViewsFingerprintOf;
GO
CREATE OR ALTER FUNCTION rpt.fn_ViewsFingerprintOf (@MonthRouting bit)
RETURNS @fingerprints TABLE (Kind char(1) COLLATE DATABASE_DEFAULT NOT NULL, Id int NOT NULL, Fingerprint varchar(64) COLLATE DATABASE_DEFAULT NOT NULL,
                            INDEX IX_ViewsFingerprint UNIQUE CLUSTERED (Kind, Id))   -- its own name, see rpt.fn_HiddenRows
AS
BEGIN
    DECLARE @g varchar(max) = CONCAT(
        N'mr=', CAST(COALESCE(@MonthRouting, 0) AS int),
        N';defs=', CONVERT(varchar(64), HASHBYTES('SHA2_256', CONCAT(
            COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.usp_GenerateTemplateViews')), N''), N'|',
            COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.usp_GenerateStableViews')), N''), N'|',
            COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_ViewsFingerprintOf')), N''), N'|',
            COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.usp_GenerateMonthView')), N''), N'|',
            COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_ViewBranchSources')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_YearTables')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_ColumnsAddedLater')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_ColumnsAddedLaterOf')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_LateColumnSql')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_RowColumnsSql')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_NameColumnsSql')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_NamesLeftOut')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_NamesLeftOutLine')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_LinkNameSql')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_OwnerConditionSql')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_ViewRowBytes')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_ViewBlockPack')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_ViewBlockRefs')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_ViewBlockLists')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_BlockViewName')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_MonthFamilies')), N''), N'|', COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.fn_MonthNames')), N''))), 2),
        N';lg=', CONVERT(varchar(64), HASHBYTES('SHA2_256', CAST((SELECT l.Language AS c, l.Ordinal AS o, l.IsActive AS a, l.DefaultLanguage AS d FROM rpt.fn_Languages() AS l ORDER BY l.Language FOR XML RAW(N'r'), TYPE) AS nvarchar(max))), 2),
        N';rn=', CONVERT(varchar(64), HASHBYTES('SHA2_256', CAST((SELECT r.FromColumnDefId AS f, r.ToColumnDefId AS t, r.IsLegacyGlobal AS g
                                                                     FROM cfg.ColumnRename AS r ORDER BY r.FromColumnDefId, r.ToColumnDefId
                                                                      FOR XML RAW(N'r'), TYPE) AS nvarchar(max))), 2),
        N';rp=', CONVERT(varchar(64), HASHBYTES('SHA2_256', CAST((SELECT b.FromColumnDefId AS f, b.ToColumnDefId AS t, b.ProjectId AS p
                                                                     FROM cfg.ColumnRenameProject AS b JOIN doc.Project AS pr ON pr.Id = b.ProjectId
                                                                    ORDER BY b.FromColumnDefId, b.ToColumnDefId, b.ProjectId
                                                                      FOR XML RAW(N'r'), TYPE) AS nvarchar(max))), 2));
    DECLARE @late TABLE (TemplateVersionId int NOT NULL, ColumnDefId int NOT NULL, TableDefId int NOT NULL, PRIMARY KEY (TemplateVersionId, ColumnDefId));
    INSERT INTO @late (TemplateVersionId, ColumnDefId, TableDefId) SELECT n.TemplateVersionId, n.ColumnDefId, n.TableDefId FROM rpt.fn_ColumnsAddedLaterOf(NULL) AS n;
    DECLARE @v TABLE (Id int NOT NULL PRIMARY KEY, TemplateId int NOT NULL, H varchar(64) COLLATE DATABASE_DEFAULT NOT NULL);
    INSERT INTO @v (Id, TemplateId, H)
    SELECT tv.Id, tv.TemplateId,
           CONVERT(varchar(64), HASHBYTES('SHA2_256', CONCAT(
               N'tpl=', CAST((SELECT t.Id AS i, t.Code AS c, tv.Id AS v, tv.[Version] AS n, tv.Layout AS l, tv.WorkflowMode AS w
                                FROM cfg.Template AS t WHERE t.Id = tv.TemplateId FOR XML RAW(N'r'), TYPE) AS nvarchar(max)),
               -- F60: the columns another version does not have (rpt.fn_ColumnsAddedLater); a new version that has them all changes nothing here.
               N';ev=', CAST((SELECT n.ColumnDefId AS i
                                FROM @late AS n
                                JOIN cfg.TableDef AS td ON td.Id = n.TableDefId AND td.IsDeleted = 0
                                JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId AND sd.IsDeleted = 0
                               WHERE n.TemplateVersionId = tv.Id
                               ORDER BY n.ColumnDefId FOR XML RAW(N'r'), TYPE) AS nvarchar(max)),
               N';sh=', CAST((SELECT sd.Id AS i, sd.Code AS c, sd.NameL10n AS e
                                FROM cfg.SheetDef AS sd WHERE sd.TemplateVersionId = tv.Id AND sd.IsDeleted = 0
                               ORDER BY sd.Id FOR XML RAW(N'r'), TYPE) AS nvarchar(max)),
               N';tb=', CAST((SELECT td.Id AS i, td.SheetDefId AS s, td.Code AS c, td.LayoutKind AS l,
                                     CASE WHEN EXISTS (SELECT 1 FROM cfg.RowDef AS mr WHERE mr.TableDefId = td.Id AND mr.MonthNumber IS NOT NULL AND mr.IsDeleted = 0) THEN 1 END AS r
                                FROM cfg.TableDef AS td JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
                               WHERE sd.TemplateVersionId = tv.Id AND sd.IsDeleted = 0 AND td.IsDeleted = 0
                               ORDER BY td.Id FOR XML RAW(N'r'), TYPE) AS nvarchar(max)),
               N';co=', CAST((SELECT cd.Id AS i, cd.TableDefId AS t, cd.Code AS c, cd.DataType AS d, cd.IsMonthColumn AS m, cd.MonthNumber AS n,
                                     cd.HeaderGroupId AS g, cd.Ordinal AS o, cd.UnitId AS u
                                -- By the table: else the server reads the columns of all versions for each version.
                                FROM cfg.SheetDef AS sd JOIN cfg.TableDef AS td ON td.SheetDefId = sd.Id
                                JOIN cfg.ColumnDef AS cd WITH (FORCESEEK (UQ_ColumnDef_ForFk (TableDefId))) ON cd.TableDefId = td.Id
                               WHERE sd.TemplateVersionId = tv.Id AND sd.IsDeleted = 0 AND td.IsDeleted = 0 AND cd.IsDeleted = 0
                               ORDER BY cd.Id FOR XML RAW(N'r'), TYPE) AS nvarchar(max)),
               N';la=', CAST((SELECT td.Id AS t, SUM(CAST(BINARY_CHECKSUM(l.RowKey, l.LabelL10n) AS bigint)) AS w
                                FROM cfg.TableDef AS td JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
                                JOIN cfg.RowDef AS l ON l.TableDefId = td.Id
                               WHERE sd.TemplateVersionId = tv.Id AND sd.IsDeleted = 0 AND td.IsDeleted = 0
                               GROUP BY td.Id ORDER BY td.Id FOR XML RAW(N'r'), TYPE) AS nvarchar(max)),
               N';al=', CAST((SELECT l.TableDefId AS t, l.ColumnDefId AS c, l.MonthNumber AS m, l.Alias AS a
                                FROM cfg.MonthInputAlias AS l JOIN cfg.TableDef AS td ON td.Id = l.TableDefId
                                JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
                               WHERE sd.TemplateVersionId = tv.Id AND sd.IsDeleted = 0 AND td.IsDeleted = 0
                               ORDER BY l.TableDefId, l.ColumnDefId, l.MonthNumber, l.Alias FOR XML RAW(N'r'), TYPE) AS nvarchar(max)),
               N';bp=', CAST((SELECT td.Id AS t
                                FROM cfg.TableDef AS td JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
                               WHERE sd.TemplateVersionId = tv.Id AND sd.IsDeleted = 0 AND td.IsDeleted = 0
                                 AND (EXISTS (SELECT 1 FROM cfg.CalculationBinding AS cb
                                               WHERE cb.TableDefId = td.Id AND cb.IsActive = 1 AND REPLACE(cb.MatchJson, CHAR(32), N'') <> N'{}')
                                      OR EXISTS (SELECT 1 FROM arc.CalcSnapshotBinding AS sb
                                                  WHERE sb.TableDefId = td.Id AND sb.IsActive = 1 AND REPLACE(sb.MatchJson, CHAR(32), N'') <> N'{}'
                                                    AND EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS sm WHERE sm.PeriodKey = sb.PeriodKey))
                                      -- R4: and the bindings approved sheets hold.
                                      OR EXISTS (SELECT 1 FROM cfg.ApprovedBindingSetItem AS f
                                                  WHERE f.TableDefId = td.Id AND REPLACE(f.MatchJson, CHAR(32), N'') <> N'{}'))
                               ORDER BY td.Id FOR XML RAW(N'r'), TYPE) AS nvarchar(max)))), 2) AS H
      FROM cfg.TemplateVersion AS tv
     WHERE tv.Status IN (1, 2);
    INSERT INTO @fingerprints (Kind, Id, Fingerprint)
    SELECT 'V', v.Id, CONVERT(varchar(64), HASHBYTES('SHA2_256', CONCAT(@g, N';v=', v.H)), 2) FROM @v AS v
    UNION ALL
    SELECT 'S', t.TemplateId,
           CONVERT(varchar(64), HASHBYTES('SHA2_256', CONCAT(@g, N';t=',
               (SELECT N',' + v2.H FROM @v AS v2 WHERE v2.TemplateId = t.TemplateId ORDER BY v2.Id
                   FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'))), 2)
      FROM (SELECT DISTINCT TemplateId FROM @v) AS t;
    RETURN;
END;
GO

-- rpt-month-rows-by-field: the ONE rule which value a month column of a table belongs to and under which name "a month is a row" gives it.
-- Asked by rpt.usp_GenerateMonthView (through @Codes), rpt.usp_DescribeDatasetSource and the coverage check of data sets
-- (ReportDatasetStore). The month is the field of the column (cfg.ColumnDef.MonthNumber); the name (Family), the first rule that fits:
--   0  the usual code <Code>_Mmm of its own month - <Code>, also when a link gives another name: data sets already read that name;
--   1  the link of the template (cfg.MonthInputAlias), the first by alphabet; OtherName - the last one, if there are several;
--   2  the columns of one header group, each month once - the code of the table;
--   3  one column a month in the whole table - the code of the table;
--   4  the same place in the header group of its month (one group a month, as many columns in each; one type and one unit) - the
--      code of the column of the first month.
-- NULL - no rule fits, the column stays as it is. Two families that would both have the code of the table take rule 4's name.
CREATE OR ALTER FUNCTION rpt.fn_MonthFamilies (@TableDefId int)
RETURNS @r TABLE (ColumnDefId int NOT NULL, Code nvarchar(128) NOT NULL, MonthNumber tinyint NOT NULL, RuleNo tinyint NULL,
                  Family nvarchar(128) NULL, OtherName nvarchar(128) NULL,
                  INDEX IX_MonthFamilies UNIQUE CLUSTERED (ColumnDefId))   -- a PRIMARY KEY here gets a new name at every run of the script
AS
BEGIN
    -- Fam - what one column of a view can hold together: numbers of any kind are one, any other type stands alone.
    DECLARE @m TABLE (Id int NOT NULL PRIMARY KEY, Code nvarchar(128) NOT NULL, Mo tinyint NOT NULL, DataType int NOT NULL, UnitId int NULL,
                      GroupId int NULL, Ordinal int NOT NULL, Fam int NOT NULL, Place int NULL, RuleNo tinyint NULL, Family nvarchar(128) NULL, Other nvarchar(128) NULL);
    INSERT INTO @m (Id, Code, Mo, DataType, UnitId, GroupId, Ordinal, Fam, RuleNo, Family)
    SELECT cd.Id, cd.Code, cd.MonthNumber, cd.DataType, cd.UnitId, cd.HeaderGroupId, cd.Ordinal,
           CASE WHEN cd.DataType IN (1, 2, 6, 8) THEN 2 ELSE cd.DataType END,
           CASE WHEN u.Usual = 1 THEN 0 END, CASE WHEN u.Usual = 1 THEN LEFT(cd.Code, LEN(cd.Code) - 4) END
      FROM cfg.ColumnDef AS cd
     CROSS APPLY (SELECT CASE WHEN LEN(cd.Code) > 4 AND RIGHT(cd.Code, 4) = N'_M' + RIGHT(N'0' + CAST(cd.MonthNumber AS nvarchar(3)), 2)
                              THEN 1 ELSE 0 END AS Usual) AS u
     WHERE cd.TableDefId = @TableDefId AND cd.IsDeleted = 0 AND cd.IsMonthColumn = 1 AND cd.MonthNumber BETWEEN 1 AND 12;

    IF EXISTS (SELECT 1 FROM @m WHERE RuleNo IS NULL)
    BEGIN
        -- 1: the link. Not where it would put two columns of one month, or two types, under one name.
        DECLARE @a TABLE (Id int NOT NULL PRIMARY KEY, Name nvarchar(128) NOT NULL, Other nvarchar(128) NULL, Mo tinyint NOT NULL, Fam int NOT NULL);
        INSERT INTO @a (Id, Name, Other, Mo, Fam)
        SELECT m.Id, MIN(l.Alias), NULLIF(MAX(l.Alias), MIN(l.Alias)), m.Mo, m.Fam
          FROM @m AS m JOIN cfg.MonthInputAlias AS l ON l.TableDefId = @TableDefId AND l.ColumnDefId = m.Id AND l.MonthNumber = m.Mo
         WHERE m.RuleNo IS NULL
         GROUP BY m.Id, m.Mo, m.Fam;
        UPDATE m SET RuleNo = 1, Family = a.Name, Other = a.Other
          FROM @m AS m JOIN @a AS a ON a.Id = m.Id
         WHERE a.Name IN (SELECT x.Name FROM @a AS x GROUP BY x.Name HAVING COUNT(*) = COUNT(DISTINCT x.Mo) AND MIN(x.Fam) = MAX(x.Fam));

        -- 2: one header group with each month once.
        DECLARE @g TABLE (GroupId int NOT NULL PRIMARY KEY, FirstMo tinyint NOT NULL);
        INSERT INTO @g (GroupId, FirstMo)
        SELECT GroupId, MIN(Mo) FROM @m WHERE RuleNo IS NULL AND GroupId IS NOT NULL
         GROUP BY GroupId HAVING COUNT(*) > 1 AND COUNT(*) = COUNT(DISTINCT Mo) AND MIN(Fam) = MAX(Fam);
        UPDATE m SET RuleNo = 2, Family = z.Code
          FROM @m AS m JOIN @g AS g ON g.GroupId = m.GroupId
          JOIN @m AS z ON z.GroupId = g.GroupId AND z.Mo = g.FirstMo AND z.RuleNo IS NULL
         WHERE m.RuleNo IS NULL;

        -- 3: one column a month among the rest.
        DECLARE @one tinyint = (SELECT MIN(Mo) FROM @m WHERE RuleNo IS NULL HAVING COUNT(*) > 1 AND COUNT(*) = COUNT(DISTINCT Mo) AND MIN(Fam) = MAX(Fam));
        IF @one IS NOT NULL
            UPDATE @m SET RuleNo = 3, Family = (SELECT z.Code FROM @m AS z WHERE z.RuleNo IS NULL AND z.Mo = @one) WHERE RuleNo IS NULL;

        -- The only value of the table has the name of the table.
        IF (SELECT COUNT(DISTINCT Family) FROM @m WHERE RuleNo IN (2, 3)) = 1
            UPDATE @m SET Family = (SELECT td.Code FROM cfg.TableDef AS td WHERE td.Id = @TableDefId) WHERE RuleNo IN (2, 3);

        -- 4: the same place in the group of its month. Columns with the usual code don't count, and only groups with a column still
        -- without a name do: one table may keep several sets of groups.
        UPDATE m SET Place = n.Place
          FROM @m AS m
          JOIN (SELECT Id, ROW_NUMBER() OVER (PARTITION BY GroupId ORDER BY Ordinal, Id) AS Place
                  FROM @m AS q
                 WHERE GroupId IS NOT NULL AND (RuleNo IS NULL OR RuleNo > 0)
                   AND EXISTS (SELECT 1 FROM @m AS x WHERE x.GroupId = q.GroupId AND x.RuleNo IS NULL)) AS n ON n.Id = m.Id;
        DECLARE @w TABLE (GroupId int NOT NULL PRIMARY KEY, Mo tinyint NOT NULL, N int NOT NULL);
        INSERT INTO @w (GroupId, Mo, N)
        SELECT GroupId, MIN(Mo), COUNT(*) FROM @m WHERE Place IS NOT NULL GROUP BY GroupId HAVING MIN(Mo) = MAX(Mo);
        IF EXISTS (SELECT 1 FROM @m WHERE RuleNo IS NULL)
           AND EXISTS (SELECT 1 FROM @w HAVING COUNT(*) > 1 AND COUNT(*) = COUNT(DISTINCT Mo) AND MIN(N) = MAX(N))
        BEGIN
            DECLARE @p TABLE (Place int NOT NULL PRIMARY KEY, FirstMo tinyint NOT NULL);
            INSERT INTO @p (Place, FirstMo)
            SELECT m.Place, MIN(m.Mo)
              FROM @m AS m JOIN @w AS w ON w.GroupId = m.GroupId
             WHERE m.Place IS NOT NULL
             GROUP BY m.Place
            HAVING MIN(m.DataType) = MAX(m.DataType) AND COUNT(m.UnitId) IN (0, COUNT(*)) AND COALESCE(MIN(m.UnitId), 0) = COALESCE(MAX(m.UnitId), 0);
            UPDATE m SET RuleNo = 4, Family = z.Code
              FROM @m AS m JOIN @w AS w ON w.GroupId = m.GroupId
              JOIN @p AS p ON p.Place = m.Place
              JOIN @w AS zw ON zw.Mo = p.FirstMo
              JOIN @m AS z ON z.GroupId = zw.GroupId AND z.Place = p.Place
             WHERE m.RuleNo IS NULL;
        END;
    END;

    INSERT INTO @r (ColumnDefId, Code, MonthNumber, RuleNo, Family, OtherName)
    SELECT Id, Code, Mo, RuleNo, Family, Other FROM @m;
    RETURN;
END;
GO

-- The names of month columns over the versions of a table (their ids, a JSON array): a name once published stays, a later version only adds.
-- A report that took a name must not lose it because the next version links the columns to another name or gets a second value. Every
-- version gives its own names (rpt.fn_MonthFamilies) to its columns, the oldest first; a name that already belongs to another column of
-- the same month is not given again if one version has both columns: two values would be mixed. Born - the version that brought the name.
CREATE OR ALTER FUNCTION rpt.fn_MonthNames (@TableDefIds nvarchar(max))
RETURNS @r TABLE (Code nvarchar(128) NOT NULL, Name nvarchar(128) NOT NULL, MonthNumber tinyint NOT NULL, RuleNo tinyint NOT NULL,
                  Born int NOT NULL, INDEX IX_MonthNames UNIQUE CLUSTERED (Code, Name),
                  INDEX IX_MonthNamesByName (Name, MonthNumber, Code))
AS
BEGIN
    -- Both directions have an index: every version asks for each of its columns (a table of 700 columns in nine versions read 59 000 pages).
    DECLARE @f TABLE (TableDefId int NOT NULL, Code nvarchar(128) NOT NULL, Mo tinyint NOT NULL, RuleNo tinyint NULL, Name nvarchar(128) NULL,
                      PRIMARY KEY (Code, TableDefId), INDEX IX_F (TableDefId, Code));
    INSERT INTO @f (TableDefId, Code, Mo, RuleNo, Name)
    SELECT t.Id, f.Code, f.MonthNumber, f.RuleNo, f.Family
      FROM (SELECT DISTINCT TRY_CAST(j.[value] AS int) AS Id FROM OPENJSON(@TableDefIds) AS j) AS t
     CROSS APPLY rpt.fn_MonthFamilies(t.Id) AS f;

    DECLARE @id int = (SELECT MIN(TableDefId) FROM @f);
    WHILE @id IS NOT NULL
    BEGIN
        INSERT INTO @r (Code, Name, MonthNumber, RuleNo, Born)
        SELECT f.Code, f.Name, n.Mo, f.RuleNo, @id
          FROM @f AS f
         CROSS APPLY (SELECT TOP (1) x.Mo FROM @f AS x WHERE x.Code = f.Code ORDER BY x.TableDefId DESC) AS n   -- the newest month of the code
         WHERE f.TableDefId = @id AND f.Name IS NOT NULL
           AND NOT EXISTS (SELECT 1 FROM @r AS r WHERE r.Code = f.Code AND r.Name = f.Name)
           AND NOT EXISTS (SELECT 1 FROM @r AS r
                             JOIN @f AS a ON a.Code = r.Code
                             JOIN @f AS b ON b.TableDefId = a.TableDefId AND b.Code = f.Code
                            WHERE r.Name = f.Name AND r.Code <> f.Code AND r.MonthNumber = n.Mo AND r.RuleNo > 0 AND f.RuleNo > 0);
        SET @id = (SELECT MIN(TableDefId) FROM @f WHERE TableDefId > @id);
    END;
    RETURN;
END;
GO

-- ══ D-573 (людина 23.11, «Додати вузькі поряд»): вʼюха «місяць - рядок» rpt.<широка>_m ПОРЯД із кожною широкою ═══════════════
-- Широкі вʼюхи (стабільні v_<Шаблон>_<Аркуш>_<Таблиця> і версійні _vN) НЕ змінюються (D-53). Для кожної згенерованої широкої
-- вʼюхи W ця процедура будує адитивну rpt.W_m (довше 128 - те саме правило: 115 символів + '_' + 12 знаків SHA-256):
--   * службові колонки (ім'я з '_') - як у W, у кожному рядку; нова службова _Month (tinyint) - одразу після _PeriodKey;
--   * місячна родина: колонки шаблону <Код>_M01..<Код>_M12 (IsMonthColumn = 1, MonthNumber = mm, ім'я закінчується _Mmm; у
--     стабільній - за ОСТАННЬОЮ версією коду, як і тип колонки W), разом із їхніми супутниками <Код>_Mmm_Text / _Id, стає
--     ОДНІЄЮ колонкою <Код> (<Код>_Text / <Код>_Id) у рядку _Month = mm; місяць без колонки - NULL;
--   * немісячні колонки шаблону - лише в рядку _Month = 0 (у місячних рядках NULL): кожна комірка W є в W_m рівно ОДИН раз, тож
--     SUM по W_m не подвоює річних значень. Рядок _Month = 0 є, лише коли немісячні колонки є (або колонок шаблону немає зовсім);
--     рядки місяців - лише ті місяці, що мають колонки;
--   * ім'я родини, яке збігається з наявною колонкою W, дістає суфікс _M; родина з різними типами членів (конфлікт типу між
--     версіями) не згортається - її колонки лишаються немісячними; повтор імені після цього - W_m не створюється.
-- Значення - ті самі вирази W (W_m читає W: CROSS APPLY VALUES), тож маршрутизація власників, аліаси, rv і rpt.ViewSlot - як у
-- W; власних рядків rpt.ViewSlot у W_m немає. Ім'я W_m, зайняте іншим обʼєктом (напр. широкою вʼюхою таблиці з кодом <X>_m), -
-- W_m не створюється (широка має перевагу). Відбиток (rpt.fn_ViewsFingerprint) включає текст цієї процедури.
-- rpt-month-rows-by-field: W_m never changes by itself - reports read it, and they count its rows. @Full = 1 builds a second view beside it,
-- W_mm, only for a stable W that has month columns with any other code (rpt.fn_MonthFamilies): all columns of W_m in their order, then the
-- new ones, and rows of their months.
-- A data set reads W_mm only if it takes a new column (rpt.fn_DatasetMonthView).
-- @Apply = 0 - лише відповідь, чи потрібен DDL (@Action Created/Altered/Unchanged/Skipped); 1 - ще й виконати (у транзакції
-- викликача, після DDL широкої). Викликають лише генератори (EXECUTE AS OWNER): окремого GRANT не потрібно.
CREATE OR ALTER PROCEDURE rpt.usp_GenerateMonthView
    @View sysname,
    @Header nvarchar(400),
    @Marker nvarchar(128),
    @Codes nvarchar(max),
    @DdlWrap nvarchar(200),
    @Apply bit,
    @Action nvarchar(16) OUTPUT,
    @Full bit = 0
AS
BEGIN
    SET NOCOUNT ON;
    DECLARE @mMarker nvarchar(200) = @Marker + CASE WHEN @Full = 1 THEN N', every month a row' ELSE N', місяць - рядок (D-573)' END,
            @suffix nvarchar(3) = CASE WHEN @Full = 1 THEN N'_mm' ELSE N'_m' END;
    DECLARE @mView nvarchar(130) = CASE WHEN LEN(@View + @suffix) > 128
                                        THEN LEFT(@View + @suffix, 115) + N'_' + LEFT(CONVERT(varchar(64), HASHBYTES('SHA2_256', @View + @suffix), 2), 12)
                                        ELSE @View + @suffix END;
    DECLARE @wid int = OBJECT_ID(N'rpt.' + QUOTENAME(@View), N'V');
    DECLARE @mid int = OBJECT_ID(N'rpt.' + QUOTENAME(@mView));
    DECLARE @existing nvarchar(max) = OBJECT_DEFINITION(@mid), @sql nvarchar(max), @list nvarchar(max), @rows nvarchar(max), @names nvarchar(max);
    SET @Action = N'Skipped';
    IF @wid IS NULL OR (@mid IS NOT NULL AND CHARINDEX(@mMarker, COALESCE(@existing, N'')) = 0)
        RETURN;

    DECLARE @yearly bit = COALESCE((SELECT MAX(j.y) FROM OPENJSON(COALESCE(@Codes, N'[]')) WITH (y tinyint N'$.y') AS j), 0);
    -- The year versions, if the table has others too (a list of literals): the layout is that of the version of the ROW, never of the newest one.
    DECLARE @yearVersions nvarchar(max) = (SELECT MAX(j.v) FROM OPENJSON(COALESCE(@Codes, N'[]')) WITH (v nvarchar(max) N'$.v') AS j);
    DECLARE @meta TABLE (Code nvarchar(128) NOT NULL PRIMARY KEY, Mo tinyint NOT NULL);
    INSERT INTO @meta (Code, Mo)
    SELECT j.c, MAX(j.m) FROM OPENJSON(COALESCE(@Codes, N'[]')) WITH (c nvarchar(128) N'$.c', m tinyint N'$.m') AS j
     WHERE j.c IS NOT NULL GROUP BY j.c;
    DECLARE @col TABLE (ColId int NOT NULL PRIMARY KEY, Name nvarchar(128) NOT NULL, TypeKey nvarchar(300) NOT NULL,
                        Kind char(1) NOT NULL, Fam nvarchar(140) NULL, Mo tinyint NULL);
    INSERT INTO @col (ColId, Name, TypeKey, Kind)
    SELECT c.column_id, c.name COLLATE DATABASE_DEFAULT,
           CONCAT(c.system_type_id, N':', c.user_type_id, N':', c.max_length, N':', c.precision, N':', c.scale, N':', c.collation_name),
           CASE WHEN LEFT(c.name, 1) = N'_' THEN 'S' ELSE 'A' END
      FROM sys.columns AS c WHERE c.object_id = @wid;
    -- Члени родин: колонка шаблону з місяцем mm і іменем <Код>_Mmm.
    UPDATE c SET Kind = 'M', Fam = LEFT(c.Name, LEN(c.Name) - 4), Mo = m.Mo
      FROM @col AS c JOIN @meta AS m ON m.Code = c.Name
     WHERE c.Kind = 'A' AND m.Mo BETWEEN 1 AND 12 AND LEN(c.Name) > 4
       AND RIGHT(c.Name, 4) = N'_M' + RIGHT(N'0' + CAST(m.Mo AS nvarchar(3)), 2);
    -- Супутники членів (<Код>_Mmm_Text / _Id), що самі не є колонками шаблону.
    UPDATE c SET Kind = 'M', Fam = b.Fam + SUBSTRING(c.Name, LEN(b.Name) + 1, 10), Mo = b.Mo
      FROM @col AS c JOIN @col AS b ON b.Kind = 'M' AND (c.Name = b.Name + N'_Text' OR c.Name = b.Name + N'_Id')
     WHERE c.Kind = 'A' AND NOT EXISTS (SELECT 1 FROM @meta AS m WHERE m.Code = c.Name);
    -- Родина з різними типами членів чи повтором місяця не згортається.
    UPDATE @col SET Kind = 'A', Fam = NULL, Mo = NULL
     WHERE Kind = 'M' AND Fam IN (SELECT Fam FROM @col WHERE Kind = 'M' GROUP BY Fam
                                   HAVING COUNT(DISTINCT TypeKey) > 1 OR COUNT(*) <> COUNT(DISTINCT Mo));

    DECLARE @out TABLE (Ord int NOT NULL PRIMARY KEY, Name nvarchar(140) NOT NULL, Kind char(1) NOT NULL, Fam nvarchar(140) NULL,
                        Src nvarchar(128) NULL);
    INSERT INTO @out (Ord, Name, Kind, Fam, Src)
    SELECT ColId * 2, Name, Kind, NULL, Name FROM @col WHERE Kind IN ('S', 'A')
    UNION ALL
    SELECT COALESCE((SELECT ColId FROM @col WHERE Name = N'_PeriodKey'), 0) * 2 + 1, N'_Month', 'T', NULL, NULL
    UNION ALL
    SELECT f.FirstId * 2, f.Name, 'F', f.Fam, f.Name0
      FROM (SELECT c.Fam, MIN(c.ColId) AS FirstId,
                   (SELECT TOP (1) x.Fam FROM @col AS x WHERE x.Kind = 'M' AND x.Fam = c.Fam ORDER BY x.ColId) AS Name,
                   (SELECT TOP (1) x.Name FROM @col AS x WHERE x.Kind = 'M' AND x.Fam = c.Fam ORDER BY x.ColId) AS Name0
              FROM @col AS c WHERE c.Kind = 'M' GROUP BY c.Fam) AS f;
    UPDATE o SET Name = o.Name + N'_M'
      FROM @out AS o
     WHERE o.Kind = 'F' AND EXISTS (SELECT 1 FROM @out AS z WHERE z.Kind <> 'F' AND z.Name = o.Name);
    -- F161: in W_mm the columns of the row stand behind the ones it had.
    UPDATE @out SET Ord = Ord + 2000000 WHERE @Full = 1 AND Kind = 'S' AND (Name IN (N'_RowParentKey', N'_RowMonth', N'_RowKind', N'_AddedAfterApproval') OR Name LIKE N'[_]RowName[_]%');
    -- F170: and the names of the sheet and of the links (rpt.fn_NameColumnsSql).
    DECLARE @nameCol TABLE (Name nvarchar(140) NOT NULL PRIMARY KEY);
    INSERT INTO @nameCol (Name)
    SELECT o.Name FROM @out AS o
     WHERE @Full = 1 AND (o.Kind = 'S' AND o.Name LIKE N'[_]SheetName[_]%'
            OR o.Kind = 'A' AND NOT EXISTS (SELECT 1 FROM @meta AS m WHERE m.Code = o.Name)
               AND EXISTS (SELECT 1 FROM @meta AS m CROSS JOIN rpt.fn_Languages() AS l WHERE o.Name = m.Code + N'_Name_' + l.Language));
    UPDATE @out SET Ord = Ord + 2000000 WHERE Name IN (SELECT n.Name FROM @nameCol AS n);
    IF EXISTS (SELECT 1 FROM @out GROUP BY Name HAVING COUNT(*) > 1)
        RETURN;   -- Skipped: ім'я не розвести

    -- Month columns with any other code (@Full = 1). They stay as they are and are given once more by
    -- month, in a column that comes last. A name that is not free is left out.
    -- A column stands under every name it has (rpt.fn_MonthNames), O - the version that brought the name.
    DECLARE @new TABLE (Name nvarchar(128) NOT NULL, Fam nvarchar(140) NOT NULL, Mo tinyint NOT NULL, O int NOT NULL,
                        ColId int NOT NULL, TypeKey nvarchar(300) NOT NULL, PRIMARY KEY (Fam, Name));
    INSERT INTO @new (Name, Fam, Mo, O, ColId, TypeKey)
    SELECT c.Name, x.n, x.m, x.o, c.ColId, c.TypeKey
      FROM OPENJSON(COALESCE(@Codes, N'[]')) WITH (c nvarchar(128) N'$.c', f nvarchar(max) N'$.f' AS JSON) AS j
     CROSS APPLY OPENJSON(j.f) WITH (n nvarchar(128) N'$.n', m tinyint N'$.m', o int N'$.o') AS x
      JOIN @col AS c ON c.Name = j.c
     WHERE @Full = 1 AND c.Kind = 'A';
    INSERT INTO @new (Name, Fam, Mo, O, ColId, TypeKey)
    SELECT c.Name, n.Fam + SUBSTRING(c.Name, LEN(n.Name) + 1, 10), n.Mo, n.O, c.ColId, c.TypeKey
      FROM @col AS c JOIN @new AS n ON c.Name = n.Name + N'_Text' OR c.Name = n.Name + N'_Id'
     WHERE c.Kind = 'A' AND NOT EXISTS (SELECT 1 FROM @meta AS m WHERE m.Code = c.Name);
    -- One type under a name: that of the version that brought it.
    DELETE n FROM @new AS n WHERE n.TypeKey <> (SELECT TOP (1) x.TypeKey FROM @new AS x WHERE x.Fam = n.Fam ORDER BY x.O, x.ColId);
    UPDATE n SET Fam = n.Fam + N'_M'
      FROM @new AS n
     WHERE EXISTS (SELECT 1 FROM @out AS z WHERE z.Name = n.Fam) AND NOT EXISTS (SELECT 1 FROM @new AS x WHERE x.Fam = n.Fam + N'_M');
    DELETE n FROM @new AS n WHERE EXISTS (SELECT 1 FROM @out AS z WHERE z.Name = n.Fam);
    -- Not all fit into the view: first these names go, the last ones first; a column of numbers never does for them.
    DELETE o
      FROM @out AS o
      JOIN (SELECT x.Name, ROW_NUMBER() OVER (ORDER BY x.Ord) AS No FROM @out AS x WHERE x.Name IN (SELECT c.Name FROM @nameCol AS c)) AS k ON k.Name = o.Name
     WHERE k.No > 1000 - (SELECT COUNT(*) FROM @out AS a WHERE a.Name NOT IN (SELECT c.Name FROM @nameCol AS c)) - (SELECT COUNT(DISTINCT n.Fam) FROM @new AS n);
    -- Not all fit into the view: the names published first stay.
    DELETE n
      FROM @new AS n
      JOIN (SELECT x.Fam, ROW_NUMBER() OVER (ORDER BY MIN(x.O), MIN(x.ColId), x.Fam) AS No FROM @new AS x GROUP BY x.Fam) AS f ON f.Fam = n.Fam
     WHERE f.No > 1000 - (SELECT COUNT(*) FROM @out);
    IF @@ROWCOUNT > 0 AND NOT EXISTS (SELECT 1 FROM @new)
        RETURN;   -- Skipped: no room for any; a view that is there stays, data sets read it
    IF @Full = 1 AND NOT EXISTS (SELECT 1 FROM @new)
    BEGIN
        IF @existing IS NULL
            RETURN;   -- nothing that W_m does not give
        SET @Action = N'Altered';
        SET @sql = N'DROP VIEW rpt.' + QUOTENAME(@mView);
        IF @Apply = 1
            EXEC sys.sp_executesql @DdlWrap, N'@d nvarchar(max)', @d = @sql;
        RETURN;
    END;
    INSERT INTO @out (Ord, Name, Kind, Fam, Src)
    SELECT 1000000 + ROW_NUMBER() OVER (ORDER BY MIN(n.O), MIN(n.ColId), n.Fam), n.Fam, 'N', n.Fam, (SELECT TOP (1) x.Name FROM @new AS x WHERE x.Fam = n.Fam ORDER BY x.ColId)
      FROM @new AS n GROUP BY n.Fam;

    DECLARE @mo TABLE (Mo tinyint NOT NULL PRIMARY KEY);
    INSERT INTO @mo (Mo) SELECT Mo FROM @col WHERE Kind = 'M' UNION SELECT Mo FROM @new;
    IF EXISTS (SELECT 1 FROM @col WHERE Kind = 'A') OR NOT EXISTS (SELECT 1 FROM @mo)
        INSERT INTO @mo (Mo) VALUES (0);

    -- In a monthly version every sheet has the columns of all months, so a value of month k may stand on the sheet of another month. Month k
    -- takes only its own sheet: its number is the same before and after its approval, and no other sheet moves it. A month without a period
    -- has no sheet of its own and stays where it stands, as in a year version. s - the monthly versions (literals), '' if the table has no others.
    DECLARE @monthly nvarchar(max) = (SELECT MAX(j.s) FROM OPENJSON(COALESCE(@Codes, N'[]')) WITH (s nvarchar(max) N'$.s') AS j);
    DECLARE @ownSheet nvarchar(max) = CASE WHEN @monthly IS NOT NULL AND EXISTS (SELECT 1 FROM @mo WHERE Mo > 0) THEN CONCAT(CAST(N'' AS nvarchar(max)), N'
NOT (mo.[_Month] > 0 AND mo.[_Month] <> w.[_PeriodKey] % 100', CASE WHEN @monthly <> N'' THEN N' AND w.[_TemplateVersion] IN (' + @monthly + N')' END, N'
           AND EXISTS (SELECT 1 FROM doc.Period AS ke JOIN doc.Project AS kp ON kp.Id = ke.ProjectId AND kp.PeriodKind = 0
                        WHERE ke.ProjectId = w.[_ProjectId] AND ke.PeriodKey = w.[_PeriodKey] / 100 * 100 + mo.[_Month]))') END;

    SET @list = STUFF((SELECT N',
       ' + CASE WHEN o.Kind = 'S' AND o.Name = N'_AddedAfterApproval'   -- F13: in the other months the row counts, as on the page
                         THEN N'CAST(CASE WHEN mo.[_Month] IN (0, w.[_PeriodKey] % 100) THEN w.[_AddedAfterApproval] ELSE 0 END AS bit) AS '
                         WHEN o.Kind = 'S' THEN N'w.' ELSE N'mo.' END + QUOTENAME(o.Name)
                       FROM @out AS o ORDER BY o.Ord FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 1, N'');
    SET @names = COALESCE((SELECT N', ' + QUOTENAME(o.Name) FROM @out AS o WHERE o.Kind IN ('A', 'F', 'N') ORDER BY o.Ord
                             FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N'');
    SET @rows = STUFF((SELECT N',
             (CAST(' + CAST(k.Mo AS nvarchar(3)) + N' AS tinyint)'
                              + COALESCE((SELECT N', ' + CASE WHEN o.Kind = 'A' AND k.Mo = 0 THEN N'w.' + QUOTENAME(o.Src)
                                                              WHEN o.Kind = 'A' THEN N'CASE WHEN 1 = 0 THEN w.' + QUOTENAME(o.Src) + N' END'
                                                              -- Columns of several versions under one name: a row has a value only in those of its own version.
                                                              WHEN o.Kind = 'N' AND EXISTS (SELECT 1 FROM @new AS n WHERE n.Fam = o.Fam AND n.Mo = k.Mo)
                                                              THEN N'COALESCE(' + STUFF((SELECT N', w.' + QUOTENAME(n.Name) FROM @new AS n
                                                                                          WHERE n.Fam = o.Fam AND n.Mo = k.Mo ORDER BY n.O, n.ColId
                                                                                            FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 2, N'') + N', NULL)'
                                                              ELSE COALESCE((SELECT N'w.' + QUOTENAME(c.Name) FROM @col AS c
                                                                              WHERE c.Kind = 'M' AND c.Fam = o.Fam AND c.Mo = k.Mo),
                                                                            N'CASE WHEN 1 = 0 THEN w.' + QUOTENAME(o.Src) + N' END') END
                                            FROM @out AS o WHERE o.Kind IN ('A', 'F', 'N') ORDER BY o.Ord
                                            FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N'')
                              + N')'
                       FROM @mo AS k ORDER BY k.Mo FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 1, N'');
    SET @sql = CONCAT(N'CREATE OR ALTER VIEW rpt.', QUOTENAME(@mView), N'
AS
', @mMarker, N': ', @Header, N'. Не редагувати руками. Читає rpt.', QUOTENAME(@View), N': місячна родина <Код>_M01..<Код>_M12 - одна колонка <Код> у рядку _Month = місяць; немісячні колонки - у рядку _Month = 0.
SELECT', @list, N'
FROM rpt.', QUOTENAME(@View), N' AS w
CROSS APPLY (VALUES', @rows, N') AS mo ([_Month]', @names, N')', CASE WHEN @yearly = 1 THEN N'
-- P-1130 AC-20: річна розкладка в місячному проєкті - кожен місяць лише у СВОЄМУ періоді (немісячне й місяць без періоду - у першому періоді року)
WHERE (' + COALESCE(N'w.[_TemplateVersion] NOT IN (' + @yearVersions + N') OR ', N'') + N'w.[_PeriodKey] = CASE WHEN mo.[_Month] BETWEEN 1 AND 12
           AND EXISTS (SELECT 1 FROM doc.Period AS pe WHERE pe.ProjectId = w.[_ProjectId] AND pe.PeriodKey = w.[_PeriodKey] / 100 * 100 + mo.[_Month])
      THEN w.[_PeriodKey] / 100 * 100 + mo.[_Month]
      ELSE COALESCE((SELECT MIN(pe.PeriodKey) FROM doc.Period AS pe WHERE pe.ProjectId = w.[_ProjectId] AND pe.PeriodKey / 100 = w.[_PeriodKey] / 100), w.[_PeriodKey]) END)' ELSE N'' END,
        CASE WHEN @yearly = 1 THEN N'
  AND ' + @ownSheet ELSE N'
WHERE ' + @ownSheet END, N';');

    IF @existing IS NOT NULL
       AND SUBSTRING(@existing, CHARINDEX(@mMarker, @existing), LEN(@existing)) COLLATE Latin1_General_BIN2
           = SUBSTRING(@sql, CHARINDEX(@mMarker, @sql), LEN(@sql)) COLLATE Latin1_General_BIN2
    BEGIN
        SET @Action = N'Unchanged';
        RETURN;
    END
    SET @Action = CASE WHEN @existing IS NULL THEN N'Created' ELSE N'Altered' END;
    IF @Apply = 1
        EXEC sys.sp_executesql @DdlWrap, N'@d nvarchar(max)', @d = @sql;
END;
GO

-- rpt-wide-view-row-size: a grouping or a hash join keeps rows of at most 8,060 bytes, and SQL Server counts every fixed column of all layers of
-- a wide view (own cell, owner's cell, own computed cell, results of the runs) - error 8618 for a report that takes all columns. A view whose
-- row would not fit carries its NUMBERS between the layers in blocks of fifty (varbinary, off-row when needed); the select list takes each
-- number out of its block, so names, types and values stay. Any narrower view keeps its text byte for byte.
-- @Cols: one object a column: n slot, w column of doc.CellValue with its value ('' - text made of several), u number, f / c the layers fam / sc,
-- s its text is in the view too, t typed values apart, r / o results (rv / orv), i given once more as <Code>_Id, fa / pa / ca / ra fragments.
-- Bytes - the row as it is, BlockBytes - with the blocks, OutBytes - the row the view gives (OutLimit: above it a source of one row a year
-- would have to carry the numbers as text, up to 30 bytes each). NameBytes - what that row has left for names (rpt.fn_NameColumnsSql) when each text
-- column of the table is filled (70 bytes, 35 letters); below zero - nothing. Sizes come from doc.CellValue itself.
CREATE OR ALTER FUNCTION rpt.fn_ViewRowBytes (@Cols nvarchar(max))
RETURNS TABLE
AS
RETURN
    WITH j AS (
        SELECT c.n, c.u, c.f, c.c, c.s, c.t, c.r, c.o, c.i,
               COALESCE((SELECT CASE WHEN TYPE_NAME(x.system_type_id) LIKE N'%char' THEN 2 ELSE x.max_length END
                           FROM sys.columns AS x WHERE x.object_id = OBJECT_ID(N'doc.CellValue') AND x.name = c.w), 2) AS W
          FROM OPENJSON(@Cols) WITH (n int N'$.n', w sysname N'$.w', u bit N'$.u', f bit N'$.f', c bit N'$.c', s bit N'$.s',
                                     t bit N'$.t', r bit N'$.r', o bit N'$.o', i bit N'$.i') AS c),
    k AS (
        SELECT COALESCE(SUM(W * (1 + f + c + t + r + o) + 2 * s * (1 + f)), 0) AS Bytes,
               COALESCE(SUM(CASE WHEN u = 0 THEN W * (1 + f + c) ELSE 0 END + 2 * s * (1 + f)), 0) AS Others,
               COALESCE(SUM(W * (1 + i) + 2 * s), 0) AS OutBytes,
               COALESCE(SUM(CASE WHEN W = 2 THEN 70 ELSE 0 END), 0) AS TextBytes
          FROM j),
    -- A block that went off-row leaves a pointer of 24 bytes. Numbers a block: ten, more only where ten do not fit - a query for one number
    -- puts its whole block together, for every row (three columns of 696: CPU +18 % with blocks of ten, +53 % with fifty).
    b AS (SELECT z.Size, COALESCE(SUM(24 * (1 + g.f + g.c + g.t + g.r + g.o)), 0) AS Bytes
            FROM (VALUES (10), (20), (50)) AS z (Size)
            LEFT JOIN (SELECT x.Size, (j.n - 1) / x.Size AS B, MAX(CAST(f AS int)) AS f, MAX(CAST(c AS int)) AS c, MAX(CAST(t AS int)) AS t,
                              MAX(CAST(r AS int)) AS r, MAX(CAST(o AS int)) AS o
                         FROM j CROSS JOIN (VALUES (10), (20), (50)) AS x (Size) WHERE j.u = 1 GROUP BY x.Size, (j.n - 1) / x.Size) AS g ON g.Size = z.Size
           GROUP BY z.Size)
    -- 600: keys, codes and service columns of the row and the bitmaps of empty values (a row is refused at run time too, error 511).
    SELECT TOP (1) 600 + k.Bytes AS Bytes, 600 + k.Others + b.Bytes AS BlockBytes, b.Size AS BlockSize, 600 + k.OutBytes AS OutBytes, 8060 AS Limit, 6600 AS OutLimit,
           8060 - 600 - k.OutBytes - k.TextBytes AS NameBytes
      FROM k CROSS JOIN b
     ORDER BY CASE WHEN 600 + k.Others + b.Bytes <= 8060 THEN b.Size ELSE 1000 - b.Size END;
GO

-- The values of one block (@Size of them) as text: the place of a value is its slot. decimal -> binary(20) never gives twenty zeros, so 0x00 is "no value".
CREATE OR ALTER FUNCTION rpt.fn_ViewBlockPack (@Slot nvarchar(20), @When nvarchar(60), @Value nvarchar(60), @Size int)
RETURNS nvarchar(max)
AS
BEGIN
    RETURN N'CAST(' + STUFF((
        SELECT N' + ISNULL(' + CASE WHEN @Value = N'q.Pack' THEN N'' ELSE N'CAST(' END + N'MAX(CASE WHEN (' + @Slot + N' - 1) % ' + CAST(@Size AS nvarchar(3)) + N' = '
             + CAST(d.N * 10 + e.N AS nvarchar(3)) + @When + N' THEN ' + @Value + N' END)'
             + CASE WHEN @Value = N'q.Pack' THEN N'' ELSE N' AS binary(20))' END + N', 0x00)'
          FROM (VALUES (0), (1), (2), (3), (4)) AS d (N) CROSS JOIN (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS e (N)
         WHERE d.N * 10 + e.N < @Size
         ORDER BY d.N * 10 + e.N FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 3, N'') + N' AS varbinary(1250))';
END;
GO

-- The select fragments of the NUMBER column @N: each layer's column (fam.v12, pc.v12, sc.cv12, pc.t12, r.rv12, rv.rv12, orv.rv12) -> its place in the block.
-- F211: the server plans every number before the first row, and a quarter of that time went into copies: COALESCE and NULLIF are opened up into CASE, so one
-- number of three layers was read ten times in the plan. Twenty zero bytes are no decimal: TRY_CAST gives NULL for them, as for a missing block.
CREATE OR ALTER FUNCTION rpt.fn_ViewBlockRefs (@Text nvarchar(max), @N int, @Size int)
RETURNS nvarchar(max)
AS
BEGIN
    DECLARE @c nvarchar(10) = CAST(@N AS nvarchar(10)), @b nvarchar(10) = CAST((@N - 1) / @Size AS nvarchar(10)), @at int = (@N - 1) % @Size;
    DECLARE @h nvarchar(60) = N'TRY_CAST(SUBSTRING(', @t nvarchar(80) = N', ' + CAST(@at * 20 + 1 AS nvarchar(5)) + N', 20) AS decimal(34, 16))';
    DECLARE @p nvarchar(300) = N'CASE WHEN SUBSTRING(#, ' + CAST(@at * 25 + 5 AS nvarchar(5)) + N', 1) = 0x01 THEN CAST(SUBSTRING(#, '
                             + CAST(@at * 25 + 6 AS nvarchar(5)) + N', 20) AS decimal(34, 16)) END';
    SET @Text = REPLACE(@Text COLLATE Latin1_General_BIN2, N'COALESCE(sc.cv' + @c + N', fam.v' + @c + N', pc.v' + @c + N')',
                        N'ISNULL(sc.cv' + @c + N', ISNULL(fam.v' + @c + N', pc.v' + @c + N'))');
    SET @Text = REPLACE(@Text COLLATE Latin1_General_BIN2, N'orv.rv' + @c, REPLACE(@p, N'#', N'orv.b' + @b));
    SET @Text = REPLACE(@Text COLLATE Latin1_General_BIN2, N'rv.rv' + @c, @h + N'rv.b' + @b + @t);
    SET @Text = REPLACE(@Text COLLATE Latin1_General_BIN2, N'r.rv' + @c, REPLACE(@p, N'#', N'r.b' + @b));
    SET @Text = REPLACE(@Text COLLATE Latin1_General_BIN2, N'fam.v' + @c, @h + N'fam.b' + @b + @t);
    SET @Text = REPLACE(@Text COLLATE Latin1_General_BIN2, N'sc.cv' + @c, @h + N'sc.b' + @b + @t);
    SET @Text = REPLACE(@Text COLLATE Latin1_General_BIN2, N'pc.v' + @c, @h + N'pc.b' + @b + @t);
    RETURN REPLACE(@Text COLLATE Latin1_General_BIN2, N'pc.t' + @c, @h + N'pc.y' + @b + @t);
END;
GO

-- Column lists of the layers with blocks: Out - of the outer grouping (one row again), In - of the inner one (a row a block, column B).
CREATE OR ALTER FUNCTION rpt.fn_ViewBlockLists (@Cols nvarchar(max), @Size int)
RETURNS @r TABLE (FamOut nvarchar(max) NULL, FamIn nvarchar(max) NULL, PcOut nvarchar(max) NULL, PcIn nvarchar(max) NULL, ScOut nvarchar(max) NULL,
                  ScIn nvarchar(max) NULL, RvOut nvarchar(max) NULL, RvRow nvarchar(max) NULL, RvIn nvarchar(max) NULL, RvOne nvarchar(max) NULL,
                  OrvOut nvarchar(max) NULL, OrvIn nvarchar(max) NULL, OrvNone nvarchar(max) NULL)
AS
BEGIN
    DECLARE @by nvarchar(10) = CAST(@Size AS nvarchar(10));
    DECLARE @c TABLE (N int NOT NULL PRIMARY KEY, U bit NOT NULL, F bit NOT NULL, C bit NOT NULL, S bit NOT NULL, T bit NOT NULL, R bit NOT NULL,
                      O bit NOT NULL, Fa nvarchar(max) NULL, Pa nvarchar(max) NULL, Ca nvarchar(max) NULL, Ra nvarchar(max) NULL);
    INSERT INTO @c (N, U, F, C, S, T, R, O, Fa, Pa, Ca, Ra)
    SELECT j.n, j.u, j.f, j.c, j.s, j.t, j.r, j.o, j.fa, j.pa, j.ca, j.ra
      FROM OPENJSON(@Cols) WITH (n int N'$.n', u bit N'$.u', f bit N'$.f', c bit N'$.c', s bit N'$.s', t bit N'$.t', r bit N'$.r', o bit N'$.o',
                                 fa nvarchar(max) N'$.fa', pa nvarchar(max) N'$.pa', ca nvarchar(max) N'$.ca', ra nvarchar(max) N'$.ra') AS j;
    -- L: 1 fam, 2 pc, 3 sc, 4 results of the own period, 5 of the owner months, 6 typed values (pc).
    DECLARE @b TABLE (L tinyint NOT NULL, B int NOT NULL, Txt nvarchar(10) NOT NULL, PRIMARY KEY (L, B));
    INSERT INTO @b (L, B, Txt)
    SELECT DISTINCT l.L, (c.N - 1) / @Size, CAST((c.N - 1) / @Size AS nvarchar(10))
      FROM @c AS c CROSS APPLY (VALUES (1, c.F), (2, CAST(1 AS bit)), (3, c.C), (4, c.R), (5, c.O), (6, c.T)) AS l (L, Has)
     WHERE c.U = 1 AND l.Has = 1;
    DECLARE @o TABLE (L tinyint NOT NULL PRIMARY KEY, Out nvarchar(max) NOT NULL);
    INSERT INTO @o (L, Out)
    SELECT l.L, COALESCE((SELECT N', MAX(CASE WHEN k.B = ' + b.Txt + CASE WHEN l.L = 6 THEN N' THEN k.T END) AS y' ELSE N' THEN k.P END) AS b' END + b.Txt
                            FROM @b AS b WHERE b.L = l.L ORDER BY b.B FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N'')
      FROM (VALUES (1), (2), (3), (4), (5), (6)) AS l (L);

    DECLARE @s nvarchar(max) = COALESCE((SELECT N', MAX(k.s' + CAST(c.N AS nvarchar(10)) + N') AS s' + CAST(c.N AS nvarchar(10))
                                           FROM @c AS c WHERE c.U = 1 AND c.S = 1 ORDER BY c.N FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
            @sf nvarchar(max) = COALESCE((SELECT N', MAX(k.s' + CAST(c.N AS nvarchar(10)) + N') AS s' + CAST(c.N AS nvarchar(10))
                                           FROM @c AS c WHERE c.U = 1 AND c.S = 1 AND c.F = 1 ORDER BY c.N FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N'');
    INSERT INTO @r (FamOut, FamIn, PcOut, PcIn, ScOut, ScIn, RvOut, RvRow, RvIn, RvOne, OrvOut, OrvIn, OrvNone)
    SELECT (SELECT Out FROM @o WHERE L = 1)
           + COALESCE((SELECT N', MAX(k.v' + CAST(c.N AS nvarchar(10)) + N') AS v' + CAST(c.N AS nvarchar(10)) FROM @c AS c WHERE c.U = 0 AND c.F = 1
                        ORDER BY c.N FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N'') + @sf,
           N', (fm.Slot - 1) / ' + @by + N' AS B'
           + COALESCE((SELECT c.Fa AS [text()] FROM @c AS c WHERE c.U = 0 AND c.F = 1 ORDER BY c.N FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N'')
           + COALESCE((SELECT N', MAX(CASE WHEN fm.Slot = ' + CAST(c.N AS nvarchar(10)) + N' THEN c.ValueString END) AS s' + CAST(c.N AS nvarchar(10))
                         FROM @c AS c WHERE c.U = 1 AND c.S = 1 AND c.F = 1 ORDER BY c.N FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N'')
           + CASE WHEN EXISTS (SELECT 1 FROM @b WHERE L = 1) THEN N', ' + rpt.fn_ViewBlockPack(N'fm.Slot', N'', N'c.ValueNumeric', @Size) + N' AS P' ELSE N'' END,
           (SELECT Out FROM @o WHERE L = 2) + (SELECT Out FROM @o WHERE L = 6)
           + COALESCE((SELECT N', MAX(k.v' + CAST(c.N AS nvarchar(10)) + N') AS v' + CAST(c.N AS nvarchar(10)) FROM @c AS c WHERE c.U = 0
                        ORDER BY c.N FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N'') + @s,
           N', (m.Slot - 1) / ' + @by + N' AS B'
           + COALESCE((SELECT c.Pa AS [text()] FROM @c AS c WHERE c.U = 0 ORDER BY c.N FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N'')
           + COALESCE((SELECT N', MAX(CASE WHEN m.Slot = ' + CAST(c.N AS nvarchar(10)) + N' THEN x.ValueString END) AS s' + CAST(c.N AS nvarchar(10))
                         FROM @c AS c WHERE c.U = 1 AND c.S = 1 ORDER BY c.N FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N'')
           + N', ' + rpt.fn_ViewBlockPack(N'm.Slot', N'', N'x.ValueNumeric', @Size) + N' AS P'
           + CASE WHEN EXISTS (SELECT 1 FROM @b WHERE L = 6)
                  THEN N', ' + rpt.fn_ViewBlockPack(N'm.Slot', N' AND x.IsCalculated = 0', N'x.ValueNumeric', @Size) + N' AS T' ELSE N'' END,
           (SELECT Out FROM @o WHERE L = 3)
           + COALESCE((SELECT N', MAX(k.cv' + CAST(c.N AS nvarchar(10)) + N') AS cv' + CAST(c.N AS nvarchar(10)) FROM @c AS c WHERE c.U = 0 AND c.C = 1
                        ORDER BY c.N FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
           N', (m.Slot - 1) / ' + @by + N' AS B'
           + COALESCE((SELECT c.Ca AS [text()] FROM @c AS c WHERE c.U = 0 AND c.C = 1 ORDER BY c.N FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N'')
           + CASE WHEN EXISTS (SELECT 1 FROM @b WHERE L = 3) THEN N', ' + rpt.fn_ViewBlockPack(N'm.Slot', N'', N'x.ValueNumeric', @Size) + N' AS P' ELSE N'' END,
           (SELECT Out FROM @o WHERE L = 4),
           COALESCE((SELECT N', rvx.b' + b.Txt FROM @b AS b WHERE b.L = 4 ORDER BY b.B FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
           N', (vm.Slot - 1) / ' + @by + N' AS B, ' + rpt.fn_ViewBlockPack(N'vm.Slot', N'', N'q.Pack', @Size) + N' AS P',
           -- One row (bindings with a condition): the finished numbers of a block side by side.
           (SELECT N', CAST(' + STUFF((SELECT N' + ' + COALESCE(N'ISNULL(CAST('
                                                + (SELECT SUBSTRING(c.Ra, 3, LEN(c.Ra) - 2 - LEN(N' AS rv' + CAST(c.N AS nvarchar(10))))
                                                     FROM @c AS c WHERE c.N = b.B * @Size + d.N * 10 + e.N + 1 AND c.R = 1 AND c.U = 1)
                                                + N' AS binary(20)), 0x00)', N'CAST(0x00 AS binary(20))')
                                         FROM (VALUES (0), (1), (2), (3), (4)) AS d (N)
                                        CROSS JOIN (VALUES (0), (1), (2), (3), (4), (5), (6), (7), (8), (9)) AS e (N)
                                        WHERE d.N * 10 + e.N < @Size
                                        ORDER BY d.N * 10 + e.N FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 3, N'') + N' AS varbinary(1250)) AS b' + b.Txt
              FROM @b AS b WHERE b.L = 4 ORDER BY b.B FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'),
           (SELECT Out FROM @o WHERE L = 5),
           N', (q.Slot - 1) / ' + @by + N' AS B, ' + rpt.fn_ViewBlockPack(N'q.Slot', N'', N'q.Pack', @Size) + N' AS P',
           (SELECT N', CAST(NULL AS varbinary(1250)) AS b' + b.Txt FROM @b AS b WHERE b.L = 5 ORDER BY b.B FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)');
    RETURN;
END;
GO

-- Name of the view beside a very wide one (rpt.usp_GenerateStableViews): the same rows, its numbers still in blocks. For the data sets only
-- (rpt.usp_DatasetYearSource): nobody picks it, the screens know views by template, sheet and table. Its slots stand in rpt.ViewSlot, and there
-- a column keeps its slot for ever: Mo = month * 10 + kind, Scope = 1 - the column is gone, its slot stays empty.
CREATE OR ALTER FUNCTION rpt.fn_BlockViewName (@View nvarchar(130))
RETURNS nvarchar(130)
AS
BEGIN
    RETURN CASE WHEN LEN(@View) + 2 > 128 THEN LEFT(@View + N'_b', 115) + N'_' + LEFT(CONVERT(varchar(64), HASHBYTES('SHA2_256', @View + N'_b'), 2), 12)
                ELSE @View + N'_b' END;
END;
GO

-- The state of views (JSON: [{"n": view}]): the object and the time of its last change for each view and the views made with it (_m, _mm, _b);
-- one that is not there counts too. rpt.ViewFingerprint keeps it: when anything else made, changed or dropped one of them, the state differs
-- and the version or the template is generated again.
-- One view at a time by its number: a join to sys.objects may read all objects, and then waits for whoever is changing any view of rpt.
CREATE OR ALTER FUNCTION rpt.fn_ViewsSig (@Views nvarchar(max))
RETURNS varchar(64)
AS
BEGIN
    DECLARE @name nvarchar(400), @id int, @changed datetime, @state nvarchar(max) = N'';
    DECLARE cur_state CURSOR LOCAL STATIC FOR
        SELECT CASE WHEN LEN(v.n + p.s) > 128 THEN LEFT(v.n + p.s, 115) + N'_' + LEFT(CONVERT(varchar(64), HASHBYTES('SHA2_256', v.n + p.s), 2), 12)
                    ELSE v.n + p.s END
          FROM OPENJSON(COALESCE(@Views, N'[]')) WITH (n nvarchar(400) N'$.n') AS v
         CROSS JOIN (VALUES (N''), (N'_m'), (N'_mm'), (N'_b')) AS p (s)
         ORDER BY v.n, p.s;
    OPEN cur_state;
    FETCH NEXT FROM cur_state INTO @name;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        SELECT @id = OBJECT_ID(N'rpt.' + QUOTENAME(@name), N'V'), @changed = NULL;
        IF @id IS NOT NULL
            SELECT @changed = o.modify_date FROM sys.objects AS o WHERE o.object_id = @id;
        SET @state = CONCAT(@state, @name, N'|', @id, N'|', CONVERT(varchar(27), @changed, 121), N';');
        FETCH NEXT FROM cur_state INTO @name;
    END
    CLOSE cur_state;
    DEALLOCATE cur_state;
    RETURN CONVERT(varchar(64), HASHBYTES('SHA2_256', @state), 2);
END;
GO

-- ⛔ D-14/D-66: застосунок DDL НЕ виконує. Він лише ВИКЛИКАЄ процедуру (при
-- публікації версії шаблону — ПІСЛЯ коміту публікації, «найкращим зусиллям»:
-- збій не відкочує публікацію, а лягає в журнал і в /health/ready; і на
-- старті), а
-- CREATE VIEW робить вона від імені ВЛАСНИКА (`EXECUTE AS OWNER`): обліковому
-- запису застосунку досить EXECUTE. Той самий шлях, що й
-- `arc.usp_EnsurePartitions`. DBA може викликати й сам:
--     EXEC rpt.usp_GenerateTemplateViews;                        -- усі версії
--     EXEC rpt.usp_GenerateTemplateViews @TemplateVersionId = 7; -- одна
--
-- ⚠ Версійність (ФВ-10.12, D-53): ім'я несе версію шаблону, а опублікована
-- версія структурно незмінна (D-16). Нова версія — нові вʼюхи; старі
-- лишаються з тими самими колонками й не видаляються ніколи.
--
-- ⚠ Ідемпотентна: текст вʼюхи — чиста функція структури версії; якщо в базі
-- вже рівно такий, ALTER не виконується (без Sch-M посеред читання SSRS).
--
-- ⚠ Службові колонки починаються з `_` — код колонки шаблону (`EcrCode`)
-- починається з літери, тож зіткнутися з ними не може. Колонки шаблону
-- унікальні в таблиці без урахування регістру (`UQ_ColumnDef`).
--
-- Тип колонки — за `ColumnDef.DataType`: String → ValueString; Int, Decimal,
-- Formula, Calculated → ValueNumeric; Bool → ValueBool; Date → ValueDate;
-- Lookup → ValueRegistryEntryId; Unit → ValueUnitId. ⚠ `Calculated` —
-- число методології з `calc.CalculationResult` (як у зрізі API; Q-17.recalc, див. нижче),
-- а коли результату немає, - те, що матеріалізовано в `doc.CellValue`.
-- AN-147: для Formula/Calculated додатково віддається колонка-супутник `<Код>_Text` (nvarchar): ValueString там, де
-- результат обчислення рядковий, тобто ПІДСУМКОВЕ числове значення колонки порожнє (для Calculated - з урахуванням
-- результату методології), інакше NULL. Числова колонка `<Код>` не змінюється.
-- ⛔ Q-17.7: @MonthRouting = 1 вмикає у вʼюхах MonthsInColumns читання значень з екземпляра ВЛАСНИКА (місячний M{m} - з
-- екземпляра періоду m, введений не-місячний - з якоря року; COALESCE із власною копією). Це те саме, що прапор
-- Collection:MonthColumnRouting (застосунок передає його сам - ReportViewGenerator); за замовчуванням 0, і текст вʼюх
-- БАЙТ-У-БАЙТ як до Q-17. DBA, що кличе процедуру руками на базі з увімкненим прапором, мусить передати @MonthRouting = 1:
--     EXEC rpt.usp_GenerateTemplateViews @MonthRouting = 1;
-- ✎ D-474: @MonthRouting - спадковий прапор «усі версії». Версія з cfg.TemplateVersion.Layout = 1 (YearWithMonthColumns)
-- маршрутизується і при @MonthRouting = 0 - рівно тим самим текстом, що й при прапорі ON. Layout = 0 - як до D-474.
-- AN-155d: @OnlyIfChanged = 1 (лише старт застосунку; публікація й DBA лишають 0 = завжди генерувати) пропускає ГЕНЕРАЦІЮ ВСІХ
-- версій (@TemplateVersionId IS NULL), якщо відбиток входів (rpt.fn_ViewsFingerprint) збігається з відбитком останньої
-- УСПІШНОЇ повної генерації (розширена властивість схеми rpt, без таблиці й міграції) і всі очікувані вʼюхи є в базі.
-- Пропуск повертає один рядок (0, N'', N'Skipped'). Відбиток пишеться ЛИШЕ після успішної повної генерації.
-- ✎ PSS-10 (аудит 20.11): CREATE OR ALTER VIEW бере Sch-M на вʼюху і стає в чергу за найдовшим читачем (звіт SSRS), а за ним -
-- УСІ нові читачі цієї вʼюхи. Тепер DDL кожної вʼюхи чекає не довше @DdlLockTimeoutMs (типово 5000 мс; SET LOCK_TIMEOUT у
-- динамічному пакеті - діє рівно на DDL), 1222/1205 - відкат транзакції ЦІЄЇ вʼюхи (мапа слотів + DDL), пауза 1 с і нова спроба,
-- до @DdlMaxAttempts (типово 3). Не вдалося - вʼюха лишається старою, рядок Action = N'Blocked', решта вʼюх генерується, відбиток
-- НЕ пишеться, а наприкінці - THROW 50424 (повторювано: застосунок відкладає задачу і повторює; після 50409/50422, як і досі,
-- кидаються вони). У транзакції викликача (@@TRANCOUNT > 0 на вході) повторів немає - помилка йде викликачу, як і раніше.
-- ✎ рев'ю M3: спільний бюджет очікування @DdlTotalBudgetMs (типово 30000 мс) на ВЕСЬ виклик: ~17 с на вʼюху x кілька
-- заблокованих вʼюх перевищували стелю команди клієнта (60 с) - клієнт отримував -2 замість 50424 і задача не повторювалась.
-- Бюджет вичерпано - решта вʼюх, яким потрібен DDL, одразу Blocked (без спроб), наприкінці той самий 50424.
-- ReportViewGenerator передає половину стелі команди.
CREATE OR ALTER PROCEDURE rpt.usp_GenerateTemplateViews
    @TemplateVersionId int = NULL,
    @MonthRouting bit = 0,
    @OnlyIfChanged bit = 0,
    @DdlLockTimeoutMs int = NULL,
    @DdlMaxAttempts int = 3,
    @DdlTotalBudgetMs int = NULL
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    -- perf-report-views-job-blocks-recalc: background generation yields to interactive work - it is the deadlock victim (1205 - PSS-10 retry).
    SET DEADLOCK_PRIORITY LOW;

    -- PSS-10: межа очікування Sch-M на DDL однієї вʼюхи і кількість спроб.
    DECLARE @entryTran int = @@TRANCOUNT, @ddlWait int = COALESCE(@DdlLockTimeoutMs, 5000), @ddlTries int = COALESCE(@DdlMaxAttempts, 3);
    DECLARE @ddlBudget int = COALESCE(@DdlTotalBudgetMs, 30000), @ddlSpent int = 0, @ddlStart datetime2(3);
    IF @ddlWait < 1 OR @ddlTries < 1 OR @ddlBudget < 1
        THROW 50017, N'rpt.usp_GenerateTemplateViews: @DdlLockTimeoutMs, @DdlMaxAttempts і @DdlTotalBudgetMs мають бути додатними.', 1;
    DECLARE @ddlWrap nvarchar(200) = N'SET LOCK_TIMEOUT ' + CAST(@ddlWait AS nvarchar(10)) + N'; EXEC sys.sp_executesql @d;';
    DECLARE @ddlAttempt int, @blocked int = 0, @blockedWho nvarchar(2000);

    -- F170: before anything that may skip or refuse a view: the long views of the version need the kinds of its columns too.
    EXEC rpt.usp_KeepColumnKinds @TemplateVersionId;

    -- Відбиток входів рахується ДО генерації: зміна шаблону посеред неї не загубиться (наступний старт побачить різницю).
    DECLARE @fp varchar(64) = rpt.fn_ViewsFingerprint(@MonthRouting);
    DECLARE @fpName sysname = N'ecr.views.fingerprint';
    DECLARE @fpSql nvarchar(400);

    DECLARE @result TABLE (TableDefId int NOT NULL, ViewName sysname NOT NULL, Action nvarchar(16) NOT NULL, Warning nvarchar(1500) NULL);
    DECLARE @tables TABLE (
        TableDefId        int NOT NULL PRIMARY KEY,
        SheetDefId        int NOT NULL,
        TemplateVersionId int NOT NULL,
        Header            nvarchar(400) NOT NULL,
        ViewName          nvarchar(400) NOT NULL);

    -- ⚠ Імена рахуються для ВСІХ опублікованих версій, а не лише для заданої:
    -- зіткнення можливе й між різними шаблонами (шаблон `A_B` аркуш `C` і
    -- шаблон `A` аркуш `B_C` дають одне ім'я).
    INSERT INTO @tables (TableDefId, SheetDefId, TemplateVersionId, Header, ViewName)
    SELECT td.Id, sd.Id, tv.Id,
           CONCAT(N'шаблон ', t.Code, N', версія ', tv.[Version], N', аркуш ', sd.Code, N', таблиця ', td.Code),
           CONCAT(N'v_', t.Code, N'_', sd.Code, N'_', td.Code, N'_v', tv.[Version])
      FROM cfg.TableDef        AS td
      JOIN cfg.SheetDef        AS sd ON sd.Id = td.SheetDefId
      JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId
      JOIN cfg.Template        AS t  ON t.Id = tv.TemplateId
     WHERE tv.Status IN (1, 2)   -- Published, Deprecated: застаріла версія вʼюх НЕ втрачає
       AND td.IsDeleted = 0 AND sd.IsDeleted = 0;

    -- Усе, що не [A-Za-z0-9_], стає `_` ("1.0.0.0" → "1_0_0_0"); CR/LF у
    -- заголовку-коментарі — пробілами.
    DECLARE @id int, @raw nvarchar(400), @pos int;
    DECLARE cur_names CURSOR LOCAL FAST_FORWARD FOR SELECT TableDefId FROM @tables;
    OPEN cur_names;
    FETCH NEXT FROM cur_names INTO @id;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        SELECT @raw = ViewName FROM @tables WHERE TableDefId = @id;
        SET @pos = PATINDEX(N'%[^A-Za-z0-9_]%', @raw COLLATE Latin1_General_BIN2);
        WHILE @pos > 0
        BEGIN
            SET @raw = STUFF(@raw, @pos, 1, N'_');
            SET @pos = PATINDEX(N'%[^A-Za-z0-9_]%', @raw COLLATE Latin1_General_BIN2);
        END

        -- ⚠ Ім'я об'єкта — не довше 128. Довше скорочується детерміновано:
        -- початок + 12 знаків SHA-256 повного імені, тож те саме ім'я
        -- виходить у кожному середовищі й на кожному прогоні.
        IF LEN(@raw) > 128
            SET @raw = LEFT(@raw, 115) + N'_'
                     + LEFT(CONVERT(varchar(64), HASHBYTES('SHA2_256', @raw), 2), 12);

        UPDATE @tables
           SET ViewName = @raw,
               Header = REPLACE(REPLACE(Header, NCHAR(13), N' '), NCHAR(10), N' ')
         WHERE TableDefId = @id;
        FETCH NEXT FROM cur_names INTO @id;
    END
    CLOSE cur_names;
    DEALLOCATE cur_names;

    DELETE FROM @tables
     WHERE @TemplateVersionId IS NOT NULL AND TemplateVersionId <> @TemplateVersionId
       AND ViewName NOT IN (SELECT t2.ViewName FROM @tables AS t2 WHERE t2.TemplateVersionId = @TemplateVersionId);

    -- ⛔ Дві таблиці з одним ім'ям вʼюхи переписували б одна одній вʼюху по
    -- черзі — SSRS читав би то одну, то іншу. Жодна з них вʼюху не отримує,
    -- решта генерується, а наприкінці — помилка з іменем. Порівняння —
    -- зіставленням бази, тобто так само, як сервер порівнює імена об'єктів.
    DECLARE @clash nvarchar(400) = (SELECT TOP (1) ViewName FROM @tables GROUP BY ViewName HAVING COUNT(*) > 1);
    -- Перелік заголовків зіткнених таблиць — у повідомлення (для журналу й health).
    DECLARE @clashWho nvarchar(1500) = STUFF((
        SELECT N'; ' + t2.Header FROM @tables AS t2 WHERE t2.ViewName = @clash ORDER BY t2.TableDefId
        FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 2, N'');
    -- perf-report-views-job-blocks-recalc: versions that did not get all views (name clash, 50422, Blocked) do not write their fingerprint.
    DECLARE @bad TABLE (TemplateVersionId int NOT NULL);
    INSERT INTO @bad (TemplateVersionId)
    SELECT t2.TemplateVersionId FROM @tables AS t2
     WHERE t2.ViewName IN (SELECT t3.ViewName FROM @tables AS t3 GROUP BY t3.ViewName HAVING COUNT(*) > 1);
    DELETE FROM @tables
     WHERE ViewName IN (SELECT t2.ViewName FROM @tables AS t2 GROUP BY t2.ViewName HAVING COUNT(*) > 1);

    DELETE FROM @tables WHERE @TemplateVersionId IS NOT NULL AND TemplateVersionId <> @TemplateVersionId;

    -- perf-report-views-job-blocks-recalc (review HIGH): the current state of each version's views (rpt.ViewFingerprint.ViewsSig).
    DECLARE @vs TABLE (TemplateVersionId int NOT NULL PRIMARY KEY, Sig varchar(64) NOT NULL);
    INSERT INTO @vs (TemplateVersionId, Sig)
    SELECT v.TemplateVersionId, rpt.fn_ViewsSig((SELECT tt.ViewName AS n FROM @tables AS tt WHERE tt.TemplateVersionId = v.TemplateVersionId FOR JSON PATH))
      FROM (SELECT DISTINCT TemplateVersionId FROM @tables) AS v;

    -- AN-155d: пропуск, якщо входи не змінилися з останньої успішної повної генерації й усі вʼюхи на місці.
    IF @OnlyIfChanged = 1 AND @TemplateVersionId IS NULL
       -- perf-report-views-job-blocks-recalc (review HIGH): and no view was written by anything else since this generator wrote it.
       AND NOT EXISTS (SELECT 1 FROM @vs AS v
                        WHERE NOT EXISTS (SELECT 1 FROM rpt.ViewFingerprint AS s
                                           WHERE s.Kind = 'V' AND s.Id = v.TemplateVersionId AND s.ViewsSig = v.Sig))
       AND @fp = (SELECT CONVERT(varchar(64), ep.value) FROM sys.extended_properties AS ep
                   WHERE ep.class = 3 AND ep.major_id = SCHEMA_ID(N'rpt') AND ep.minor_id = 0 AND ep.name = @fpName)
       AND NOT EXISTS (SELECT 1 FROM @tables AS tt WHERE OBJECT_ID(N'rpt.' + QUOTENAME(tt.ViewName), N'V') IS NULL)
       -- ✎ D-573: і вʼюха «місяць - рядок» кожної (ім'я - правило rpt.usp_GenerateMonthView).
       AND NOT EXISTS (SELECT 1 FROM @tables AS tt
                        WHERE OBJECT_ID(N'rpt.' + QUOTENAME(CASE WHEN LEN(tt.ViewName) + 2 > 128
                                                                 THEN LEFT(tt.ViewName + N'_m', 115) + N'_' + LEFT(CONVERT(varchar(64), HASHBYTES('SHA2_256', tt.ViewName + N'_m'), 2), 12)
                                                                 ELSE tt.ViewName + N'_m' END)) IS NULL)
       -- Q-17.slotmap: вʼюха, що читає мапу слотів, має свої рядки в rpt.ViewSlot (інакше - перегенерувати, а не пропустити).
       AND NOT EXISTS (SELECT 1 FROM @tables AS tt
                         JOIN sys.sql_expression_dependencies AS dep
                           ON dep.referencing_id = OBJECT_ID(N'rpt.' + QUOTENAME(tt.ViewName), N'V') AND dep.referenced_id = OBJECT_ID(N'rpt.ViewSlot', N'U')
                        WHERE NOT EXISTS (SELECT 1 FROM rpt.ViewSlot AS vs WHERE vs.ViewName = tt.ViewName))
    BEGIN
        SELECT CAST(0 AS int) AS TableDefId, CAST(N'' AS nvarchar(400)) AS ViewName, CAST(N'Skipped' AS nvarchar(16)) AS Action, CAST(NULL AS nvarchar(1500)) AS Warning;
        RETURN;
    END

    -- perf-report-views-job-blocks-recalc (RECALC-SQL-PROFILE-1219 S6, AC-2): fingerprint of EACH version (before generation, like @fp).
    -- The "all templates, only changed" run skips a version whose fingerprint equals the one stored after its last successful
    -- generation and whose views all exist (same check as the skip above): a change of another template does not touch this
    -- version's views. Skipped tables are rows Action = N'Skipped'.
    DECLARE @vfp TABLE (TemplateVersionId int NOT NULL PRIMARY KEY, Fingerprint varchar(64) NOT NULL);
    INSERT INTO @vfp (TemplateVersionId, Fingerprint)
    SELECT f.Id, f.Fingerprint FROM rpt.fn_ViewsFingerprintOf(@MonthRouting) AS f
     WHERE f.Kind = 'V' AND f.Id IN (SELECT tt.TemplateVersionId FROM @tables AS tt);
    -- One version (the job after a publication) as well: the run over all templates may have made its views just before.
    IF @OnlyIfChanged = 1
        DELETE FROM @tables
        OUTPUT deleted.TableDefId, deleted.ViewName, N'Skipped' INTO @result (TableDefId, ViewName, Action)
         WHERE TemplateVersionId IN (
               SELECT f.TemplateVersionId FROM @vfp AS f
                 JOIN rpt.ViewFingerprint AS s ON s.Kind = 'V' AND s.Id = f.TemplateVersionId AND s.Fingerprint = f.Fingerprint
                 JOIN @vs AS v ON v.TemplateVersionId = f.TemplateVersionId AND v.Sig = s.ViewsSig
                WHERE NOT EXISTS (SELECT 1 FROM @tables AS tt
                                   WHERE tt.TemplateVersionId = f.TemplateVersionId
                                     AND (OBJECT_ID(N'rpt.' + QUOTENAME(tt.ViewName), N'V') IS NULL
                                          OR OBJECT_ID(N'rpt.' + QUOTENAME(CASE WHEN LEN(tt.ViewName) + 2 > 128
                                                                               THEN LEFT(tt.ViewName + N'_m', 115) + N'_' + LEFT(CONVERT(varchar(64), HASHBYTES('SHA2_256', tt.ViewName + N'_m'), 2), 12)
                                                                               ELSE tt.ViewName + N'_m' END)) IS NULL
                                          -- Its own text, not the list of dependencies: that one is locked while anybody changes another view.
                                          OR (CHARINDEX(N'rpt.ViewSlot', OBJECT_DEFINITION(OBJECT_ID(N'rpt.' + QUOTENAME(tt.ViewName), N'V'))) > 0
                                              AND NOT EXISTS (SELECT 1 FROM rpt.ViewSlot AS vs WHERE vs.ViewName = tt.ViewName)))));

    DECLARE @sheet int, @header nvarchar(400), @view sysname;
    DECLARE @select nvarchar(max), @selectText nvarchar(max), @joins nvarchar(max), @sql nvarchar(max), @existing nvarchar(max), @message nvarchar(2048);
    DECLARE @colId int, @colCode nvarchar(64), @colType tinyint, @alias nvarchar(16), @n int;
    -- Q-17.7: власність значень MonthsInColumns (місячний стовпець M{m} — в екземплярі періоду m,
    -- введений не-місячний — в екземплярі-якорі року). @monthMask: біт m — потрібен власник-місяць m.
    DECLARE @limCols int, @limText int;   -- B6 L8 / B170: бюджет 1024 колонок
    DECLARE @layout tinyint, @isMonth bit, @monthNo tinyint, @isInput bit, @monthMask int, @needAnchor bit,
            @ownerRows nvarchar(max), @ownerCells nvarchar(max), @valueCol nvarchar(128), @extra int, @mi int;
    -- Q-17.fix (B1): умовні агрегації значень власників - по одному OUTER APPLY на власника (OwnerNo: -1 власна копія,
    -- 0 якір року, 1..12 місяць), а не по приєднанню doc.CellValue на колонку.
    DECLARE @routed bit, @raw1 nvarchar(64), @agg nvarchar(max), @aggBody nvarchar(max);
    DECLARE @marker nvarchar(64) = N'-- Згенеровано rpt.usp_GenerateTemplateViews';
    DECLARE @failure nvarchar(2048);
    -- Q-17.recalc: результати методологій для колонок Calculated (див. нижче). @selectRv - той самий список колонок, але
    -- Calculated читається з результатів; @rvIds / @rvAgg - колонки й їхні агрегати; @rvApply - сам OUTER APPLY.
    DECLARE @selectRv nvarchar(max), @valueColRv nvarchar(256), @rvIds nvarchar(max), @rvAgg nvarchar(max), @rvApply nvarchar(max), @selectTextRv nvarchar(max);
    -- Q-17.perf (бюджети Land, рішення людини 28.10): rv - НАБОРОВО (дві похідні таблиці по (документ, період, RowKey) замість
    -- OUTER APPLY на рядок з ~45 seek-ів); @rvPack - агрегати пакетів у похідних, @rvExprs - вибір «власний > загальний» у
    -- скалярному apply rv; @rvPred - є прив'язка з предикатом MatchJson (тоді лишається посередній apply на рядок).
    -- @plainAgg / @plainCnt - при прапорі ON усі НЕмаршрутизовані колонки читає ОДИН apply pc замість c<n> на колонку.
    DECLARE @late TABLE (Seq int NOT NULL PRIMARY KEY, Ids nvarchar(max) NOT NULL);   -- F60
    DECLARE @lateJoin nvarchar(max);
    DECLARE @held nvarchar(max), @stateJoin nvarchar(max), @ownerState nvarchar(max);   -- R4: the bindings of an approved sheet month
    DECLARE @rvPack nvarchar(max), @rvChoose nvarchar(max), @rvExprs nvarchar(max), @rvPred bit, @rvDer nvarchar(max), @rvOwn nvarchar(max), @rvGen nvarchar(max),
            @plainAgg nvarchar(max), @plainCnt int, @numRef nvarchar(max), @strRef nvarchar(max),
            @famAgg nvarchar(max), @pkExpr nvarchar(16), @rvRef nvarchar(8), @fromSql nvarchar(max), @tiAp nvarchar(max), @rowApply nvarchar(max);
    -- RS (копії аркушів): службові колонки _SheetCopyOrdinal/_SheetDisplayName — у КІНЦІ списку (адитивні, як <Код>_Text).
    DECLARE @sheetNameLit nvarchar(max), @copyCols nvarchar(max), @rowCols nvarchar(max), @sheetGroupJoin nvarchar(max), @links nvarchar(max), @nameCols nvarchar(max), @nameJoins nvarchar(max), @namesOut nvarchar(1500), @lead nvarchar(20) = N',
       ';
    -- Q-17.slotmap: агрегати за слотом (pc / sc), літерал імені вʼюхи, бажані рядки rpt.ViewSlot і чи їх треба переписати.
    DECLARE @plainAggS nvarchar(max), @scAggS nvarchar(max), @vnLit nvarchar(300), @useSlots bit, @mapDiff bit, @ddl bit;
    DECLARE @mCodes nvarchar(max), @mNeed bit, @mAction nvarchar(16);   -- ✎ D-573: вʼюха _m
    -- ✎ P5 (project-window §10.4): архівна гілка - той самий текст SELECT..WHERE, що й гаряча (форма pc), з архівними джерелами;
    -- @pcBody - її текст, @arcCnt / @arcRv / @arcOrv - таблиці в ній і чи є там rv / orv; @body / @hotCnt - те саме гарячої.
    -- ✎ F-9 (RPT-VIEWS-2026-12): гаряча гілка без маршрутизації (@mr = 0) більше НЕ має форми «LEFT JOIN doc.CellValue на колонку»:
    -- ~200 приєднань + архівна гілка UNION ALL компілювалися 15-150+ с (план не кешується між різними літералами фільтра,
    -- оптимізатор упирається в TimeOut, час залежить від статистики), хоча рядків 0. Тепер обидві гілки - форма pc (один apply).
    DECLARE @pcBody nvarchar(max), @body nvarchar(max), @arcCnt int, @arcRv bit, @arcOrv bit, @hotCnt int, @limExtra int;
    DECLARE @slot TABLE (ColumnDefId int NOT NULL, Slot int NOT NULL, Mo int NULL, PRIMARY KEY (ColumnDefId, Slot));
    -- D-474: маршрутизація місяців версії поточної вʼюхи (@MonthRouting = 1 або cfg.TemplateVersion.Layout = 1).
    DECLARE @mr bit;
    -- ✎ LAND-YEAR L5 (D-544): обчислювані колонки (Formula 6, Calculated 8) версії з Layout = 1 (YearWithMonthColumns) мають
    -- того самого власника, що й введені (MonthColumnRouter.OwnerOf з RoutesComputedVersion): місячна C_Mm - екземпляр періоду m,
    -- не-місячна - якір року; власна копія рядка перегляду ЗАТІНЕНА повністю (MonthRoutedCellStore), Calculated - число
    -- актуального прогону періоду-власника (CalculatedCellOverlay L2b). Спадковий прапор @MonthRouting сам обчислюваних
    -- НЕ маршрутизує - лише @rc (розкладка версії). Копії аркушів і не-місячні проєкти - власна копія, як і в API.
    -- @rc - версія вʼюхи з Layout = 1; @rcCol - поточна колонка маршрутизована обчислювана; @rcSlots - їхні слоти (поза sc);
    -- @owner - умова «рядок читає власника» (місячний проєкт, оригінал аркуша); @orv* - числа прогонів власників (L5b).
    DECLARE @rc bit, @rcCol bit, @rcSlots nvarchar(max), @owner nvarchar(200), @orvIds nvarchar(max),
            @orvPack nvarchar(max), @orvExprs nvarchar(max), @orvStub nvarchar(max), @orvText nvarchar(max), @orvOn bit;
    SET @owner = N'p.PeriodKind = 0 AND ti.SheetCopyId IS NULL';
    -- ✎ PERF (B-rpt 23.11): фрагменти тексту колонки - рядком на колонку (Seq = @n), склеюються ОДИН раз після циклу (FOR XML PATH,
    -- D-101): дописування до nvarchar(max) у циклі копіювало весь рядок щоразу (квадратично). Порядок і байти тексту ті самі.
    DECLARE @acc TABLE (Seq int NOT NULL PRIMARY KEY, Sel nvarchar(max) NOT NULL, SelText nvarchar(max) NOT NULL, SelRv nvarchar(max) NOT NULL,
                        SelTextRv nvarchar(max) NOT NULL, Joins nvarchar(max) NOT NULL, PlainAgg nvarchar(max) NOT NULL, PlainAggS nvarchar(max) NOT NULL,
                        ScAggS nvarchar(max) NOT NULL, FamAgg nvarchar(max) NOT NULL, RvIds nvarchar(max) NOT NULL, RvAgg nvarchar(max) NOT NULL,
                        RvPack nvarchar(max) NOT NULL, RvExprs nvarchar(max) NOT NULL, OrvIds nvarchar(max) NOT NULL,
                        OrvPack nvarchar(max) NOT NULL, OrvExprs nvarchar(max) NOT NULL, OrvStub nvarchar(max) NOT NULL,
                        RcSlots nvarchar(max) NOT NULL);
    -- perf-report-views-job-blocks-recalc: column attributes for the set-based fragment step (one row per column, Seq = slot number).
    DECLARE @cf TABLE (Seq int NOT NULL PRIMARY KEY, ColId int NOT NULL, Code nvarchar(64) NOT NULL, DataType tinyint NOT NULL,
                       IsMonth bit NOT NULL, MonthNo tinyint NULL, Raw1 nvarchar(32) NOT NULL, Routed bit NOT NULL, RcCol bit NOT NULL,
                       HasText bit NOT NULL, N nvarchar(10) NOT NULL, I nvarchar(10) NOT NULL);

    -- rpt-wide-view-row-size: the row of the view is too wide - its numbers go in blocks; the texts around the lists of the layers (N'' = as before).
    DECLARE @vc nvarchar(max), @blk bit, @size int, @famHead nvarchar(max), @famTail nvarchar(300), @pcHead nvarchar(max), @pcTail nvarchar(100), @scHead nvarchar(max),
            @rvHead nvarchar(max), @rvTail nvarchar(100), @rvSlot nvarchar(500), @orvTail nvarchar(100), @orvEnd nvarchar(100);

    DECLARE @tvId int;
    -- F60: read once for the whole run, after the fingerprints: a version published meanwhile makes the next run generate again.
    DECLARE @added TABLE (TableDefId int NOT NULL, ColumnDefId int NOT NULL PRIMARY KEY, Code nvarchar(100) COLLATE DATABASE_DEFAULT NOT NULL);
    INSERT INTO @added (TableDefId, ColumnDefId, Code) SELECT n.TableDefId, n.ColumnDefId, n.Code FROM rpt.fn_ColumnsAddedLaterOf((SELECT v.TemplateId FROM cfg.TemplateVersion AS v WHERE v.Id = @TemplateVersionId)) AS n;
    DECLARE cur_views CURSOR LOCAL FAST_FORWARD FOR
        SELECT TableDefId, SheetDefId, Header, ViewName, TemplateVersionId FROM @tables ORDER BY TableDefId;
    OPEN cur_views;
    FETCH NEXT FROM cur_views INTO @id, @sheet, @header, @view, @tvId;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        SELECT @pcBody = NULL, @arcCnt = 0, @arcRv = 0, @arcOrv = 0;
        -- ⚠ Цикл, а не `STRING_AGG`: підлога сервера — 2016 SP1 (`D-101`).
        SELECT @select = N'', @selectText = N'', @joins = N'', @n = 0,
               @ownerRows = N'', @ownerCells = N'', @monthMask = 0, @needAnchor = 0, @extra = 0,
               @selectRv = N'', @rvIds = N'', @rvAgg = N'', @rvApply = N'', @selectTextRv = N'',
               @rvPack = N'', @rvChoose = N'', @rvExprs = N'', @plainAgg = N'', @plainCnt = 0,
               @plainAggS = N'', @scAggS = N'', @vnLit = N'N''' + REPLACE(@view, N'''', N'''''') + N'''';
        DELETE FROM @slot;
        DELETE FROM @acc;
        -- fx-month-rows-two-numbers: a year table with its months in rows is kept once, but shows its rows in every month, as before: like a table
        -- with months in columns (0) that has none, so each month reads the year's first one. F75: with month columns it is read like (0) too.
        SET @layout = (SELECT COALESCE(yt.ReadAs, td.LayoutKind) FROM cfg.TableDef AS td LEFT JOIN rpt.fn_YearTables() AS yt ON yt.TableDefId = td.Id WHERE td.Id = @id);
        -- D-474: маршрутизація місяців ДЛЯ ЦІЄЇ ВЕРСІЇ - прапор (усі версії) або розкладка версії YearWithMonthColumns (1).
        -- Прапор ON або Layout = 0 - текст вʼюхи рівно той самий, що до D-474.
        SET @mr = CASE WHEN @MonthRouting = 1
                         OR EXISTS (SELECT 1 FROM cfg.SheetDef AS lsd JOIN cfg.TemplateVersion AS ltv ON ltv.Id = lsd.TemplateVersionId
                                     WHERE lsd.Id = @sheet AND ltv.Layout = 1) THEN 1 ELSE 0 END;
        -- ✎ L5: обчислювані маршрутизуються лише за розкладкою версії (та сама умова, без прапора).
        SET @rc = CASE WHEN EXISTS (SELECT 1 FROM cfg.SheetDef AS lsd JOIN cfg.TemplateVersion AS ltv ON ltv.Id = lsd.TemplateVersionId
                                     WHERE lsd.Id = @sheet AND ltv.Layout = 1) THEN 1 ELSE 0 END;
        SELECT @rcSlots = N'', @orvIds = N'', @orvPack = N'', @orvExprs = N'', @orvStub = N'', @orvText = N'', @orvOn = 0;
        SELECT @blk = 0, @famHead = N'', @famTail = N'', @pcHead = N'', @pcTail = N'', @scHead = N'', @rvHead = N'', @rvTail = N'', @rvSlot = N'', @orvTail = N'', @orvEnd = N'';
        -- Q-17.perf: чи є в таблиці активна прив'язка з предикатом MatchJson (тоді rv - посередній apply на рядок, нижче).
        -- rv наборового варіанта стає колонками apply-джерела рядків r (alias r), посередній - окремим apply rv.
        -- ✎ P5: живі прив'язки АБО прив'язки знімка заархівованого періоду (архівна гілка читає знімок тією самою формою rv).
        SET @rvPred = CASE WHEN EXISTS (SELECT 1 FROM cfg.CalculationBinding
                                         WHERE IsActive = 1 AND TableDefId = @id AND REPLACE(MatchJson, CHAR(32), N'') <> N'{}')
                                 OR EXISTS (SELECT 1 FROM arc.CalcSnapshotBinding AS sb
                                             WHERE sb.IsActive = 1 AND sb.TableDefId = @id AND REPLACE(sb.MatchJson, CHAR(32), N'') <> N'{}'
                                               AND EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS sm WHERE sm.PeriodKey = sb.PeriodKey))
                                 OR EXISTS (SELECT 1 FROM cfg.ApprovedBindingSetItem AS f
                                             WHERE f.TableDefId = @id AND REPLACE(f.MatchJson, CHAR(32), N'') <> N'{}') THEN 1 ELSE 0 END;
        -- R4: the set of the row's sheet month: the approval's, 0 = the present bindings. A version without approval has no sets (a state
        -- left from the time before means nothing there). The state (a) is joined before the calculation, so the whole costs one table
        -- more per read of bindings and one state for the owner months. The table counters below do NOT count them: a counter of the
        -- contract (250 columns fit) must not change, and since F-9 the query needs far fewer tables than it says.
        SET @held = CASE WHEN EXISTS (SELECT 1 FROM cfg.SheetDef AS hsd JOIN cfg.TemplateVersion AS htv ON htv.Id = hsd.TemplateVersionId
                                       WHERE hsd.Id = @sheet AND htv.WorkflowMode = 0)
                         THEN N'ISNULL(a.ApprovedBindingSetId, 0)' ELSE N'0' END;
        SET @stateJoin = CONCAT(N'
LEFT JOIN wf.ApprovalState AS a ON a.DocumentId = d.Id AND a.SheetDefId = ', CAST(@sheet AS nvarchar(10)),
N' AND a.PeriodKey = ti.PeriodKey
                               AND (a.SheetCopyId = ti.SheetCopyId OR (a.SheetCopyId IS NULL AND ti.SheetCopyId IS NULL))
LEFT JOIN rpt.fn_ArchivedMonths() AS am ON am.ProjectId = d.ProjectId AND am.PeriodKey = ti.PeriodKey');
        SET @ownerState = CONCAT(N'
                                                          LEFT JOIN wf.ApprovalState AS oa ON oa.DocumentId = oi.DocumentId AND oa.SheetDefId = ',
                                 CAST(@sheet AS nvarchar(10)), N' AND oa.PeriodKey = oi.PeriodKey AND oa.SheetCopyId IS NULL');
        SET @rvRef = CASE WHEN @rvPred = 0 THEN N'r' ELSE N'rv' END;
        SELECT @fromSql = N'', @tiAp = N'', @rowApply = N'', @famAgg = N'';
        -- B6 L8 (Аудит-2 17.11): ліміт SQL Server - 1024 колонки у вʼюсі. Річна Land T9_07 (590 колонок, 448 обчислюваних)
        -- з супутниками `<Код>_Text` давала 1051 -> 4505 на CREATE VIEW, і помилка обривала генерацію РЕШТИ вʼюх версії
        -- (41 з 83). Бюджет: колонки + супутники + запас 24 на службові (зараз 13).
        -- B170 (людина 18.11 ~00:35Z, квіз «У всіх річних», D-547): у версії з річною розкладкою (Layout = 1, @rc) МІСЯЧНА
        -- Formula/Calculated колонка (_Mnn) НІКОЛИ не має супутника _Text; супутники немісячних лишаються, місячні розкладки
        -- (Layout = 0) - без змін, вʼюха одна на таблицю. Не вміщається й так - 50422 наприкінці, як для ліміту 250 таблиць
        -- нижче: ця таблиця без вʼюхи, інші таблиці генеруються.
        SELECT @limCols = COUNT(*),
               @limText = COALESCE(SUM(CASE WHEN c.DataType IN (6, 8) AND NOT (@rc = 1 AND c.IsMonthColumn = 1) AND tx.Id IS NULL
                                            THEN 1 ELSE 0 END), 0)
        FROM cfg.ColumnDef AS c
        LEFT JOIN cfg.ColumnDef AS tx ON tx.TableDefId = @id AND tx.IsDeleted = 0 AND tx.Code = c.Code + N'_Text'
        WHERE c.TableDefId = @id AND c.IsDeleted = 0;
        IF @limCols + @limText + 24 > 1024
        BEGIN
            SET @failure = COALESCE(@failure, CONCAT(N'rpt.usp_GenerateTemplateViews: ', @header, N' (таблиця ', @id,
                                  N') має ', @limCols, N' колонок і ', @limText,
                                  N' супутників _Text, вʼюха вміщує щонайбільше 1024 колонки.'));
            INSERT INTO @bad (TemplateVersionId) VALUES (@tvId);
            GOTO next_table;
        END
        -- ✎ perf-report-views-job-blocks-recalc (RECALC-SQL-PROFILE-1219 S6): the column fragments are built SET-BASED - one
        -- INSERT for all columns of the table (the former loop ran ~4 statements per column: 143 k iterations, 624 s for all
        -- templates, and slowed a month recalculation from 4 s to 36 s). Each expression below is the former loop body one to
        -- one, so the view text is byte-identical (ReportViewGenerationWorkTests: golden of main 1b6a4a22f).
        DELETE FROM @cf;
        INSERT INTO @cf (Seq, ColId, Code, DataType, IsMonth, MonthNo, Raw1, Routed, RcCol, HasText, N, I)
        SELECT k.Seq, k.Id, k.Code, k.DataType, k.IsMonthColumn, k.MonthNumber, k.Raw1, k.Routed,
               CASE WHEN k.Routed = 1 AND k.DataType IN (6, 8) THEN 1 ELSE 0 END,
               CASE WHEN k.DataType IN (6, 8) AND NOT (@rc = 1 AND k.IsMonthColumn = 1)   -- B170 / D-547: year layout - month columns without _Text
                         AND NOT EXISTS (SELECT 1 FROM cfg.ColumnDef AS tx
                                          WHERE tx.TableDefId = @id AND tx.IsDeleted = 0 AND tx.Code = k.Code + N'_Text')
                    THEN 1 ELSE 0 END,
               CAST(k.Seq AS nvarchar(10)), CAST(k.Id AS nvarchar(10))
          FROM (SELECT CAST(ROW_NUMBER() OVER (ORDER BY c.Id) AS int) AS Seq, c.Id, CAST(c.Code AS nvarchar(64)) AS Code, c.DataType,
                       c.IsMonthColumn, c.MonthNumber,
                       CASE c.DataType WHEN 0 THEN N'ValueString' WHEN 3 THEN N'ValueBool' WHEN 4 THEN N'ValueDate'
                                       WHEN 5 THEN N'ValueRegistryEntryId' WHEN 7 THEN N'ValueUnitId' ELSE N'ValueNumeric' END AS Raw1,
                       -- Q-17.7 / L5: MonthsInColumns - an entered column (and a calculated one of a Layout = 1 version) is read from the owner.
                       CASE WHEN @mr = 1 AND @layout = 0 AND (c.DataType NOT IN (6, 8) OR (@rc = 1 AND c.DataType IN (6, 8)))
                                 AND (c.IsMonthColumn = 0 OR c.MonthNumber BETWEEN 1 AND 12) THEN 1 ELSE 0 END AS Routed
                  FROM cfg.ColumnDef AS c
                 WHERE c.TableDefId = @id AND c.IsDeleted = 0) AS k;

        -- The fragments (columns of @acc) - the per-column texts of the former loop; aggregates by cell key (x.ColumnDefId), by
        -- slot (m.Slot / fm.Slot) and the reference expressions (value, number, string, number with the methodology result).
        INSERT INTO @acc (Seq, Sel, SelText, SelRv, SelTextRv, Joins, PlainAgg, PlainAggS, ScAggS, FamAgg, RvIds, RvAgg, RvPack, RvExprs,
                          OrvIds, OrvPack, OrvExprs, OrvStub, RcSlots)
        SELECT f.Seq,
               N',
       ' + e.ValueCol + N' AS ' + QUOTENAME(f.Code),
               CASE WHEN f.HasText = 1 THEN N',
       CASE WHEN ' + e.NumRef + N' IS NULL THEN ' + e.StrRef + N' END AS ' + QUOTENAME(f.Code + N'_Text') ELSE N'' END,
               N',
       ' + v.ValueColRv + N' AS ' + QUOTENAME(f.Code),
               CASE WHEN f.HasText = 1 THEN N',
       CASE WHEN ' + CASE WHEN f.DataType = 8 AND f.RcCol = 1 THEN v.ValueColRv   -- L5b: the owner's final number
                          WHEN f.DataType = 8 THEN N'COALESCE(' + @rvRef + N'.rv' + f.N + N', ' + e.NumRef + N')'
                          ELSE e.NumRef END
                    + N' IS NULL THEN ' + e.StrRef + N' END AS ' + QUOTENAME(f.Code + N'_Text') ELSE N'' END,
               N'',
               N', ' + a.AggX + N' AS v' + f.N
                   + CASE WHEN f.DataType IN (6, 8) THEN N', MAX(CASE WHEN x.ColumnDefId = ' + f.I + N' THEN x.ValueString END) AS s' + f.N ELSE N'' END,
               N', ' + a.AggM + N' AS v' + f.N
                   + CASE WHEN f.DataType IN (6, 8) THEN N', MAX(CASE WHEN m.Slot = ' + f.N + N' THEN x.ValueString END) AS s' + f.N ELSE N'' END,
               CASE WHEN f.Routed = 1 AND f.RcCol = 0 AND @rc = 0 THEN N', ' + a.AggM + N' AS cv' + f.N ELSE N'' END,   -- a year layout reads no own computed copy
               CASE WHEN f.Routed = 1
                    THEN N', ' + a.AggF + N' AS v' + f.N
                         + CASE WHEN f.RcCol = 1 THEN N', MAX(CASE WHEN fm.Slot = ' + f.N + N' THEN c.ValueString END) AS s' + f.N ELSE N'' END
                    ELSE N'' END,
               CASE WHEN f.DataType = 8 THEN N', ' + f.I ELSE N'' END,
               CASE WHEN f.DataType = 8 THEN N', CAST(NULLIF(SUBSTRING(MAX(CASE WHEN q.ColumnDefId = ' + f.I
                                             + N' THEN q.Pack END), 11, 60), ''N'') AS decimal(34, 16)) AS rv' + f.N ELSE N'' END,
               CASE WHEN f.DataType = 8 THEN N', MAX(CASE WHEN q.ColumnDefId = ' + f.I + N' THEN q.Pack END) AS p' + f.N ELSE N'' END,
               CASE WHEN f.DataType = 8 THEN N', CASE WHEN SUBSTRING(rvx.p' + f.N + N', 5, 1) = 0x01 THEN CAST(SUBSTRING(rvx.p'
                                             + f.N + N', 6, 20) AS decimal(34, 16)) END AS rv' + f.N ELSE N'' END,
               CASE WHEN f.DataType = 8 AND f.RcCol = 1 THEN N', ' + f.I ELSE N'' END,
               CASE WHEN f.DataType = 8 AND f.RcCol = 1 THEN N', MAX(CASE WHEN q.Slot = ' + f.N + N' THEN q.Pack END) AS p' + f.N ELSE N'' END,
               CASE WHEN f.DataType = 8 AND f.RcCol = 1 THEN N', CASE WHEN SUBSTRING(k.p' + f.N + N', 5, 1) = 0x01 THEN CAST(SUBSTRING(k.p'
                                                             + f.N + N', 6, 20) AS decimal(34, 16)) END AS rv' + f.N ELSE N'' END,
               CASE WHEN f.DataType = 8 AND f.RcCol = 1 THEN N', CAST(NULL AS decimal(34, 16)) AS rv' + f.N ELSE N'' END,
               CASE WHEN f.Routed = 1 AND f.RcCol = 1 THEN N',' + f.N ELSE N'' END
          FROM @cf AS f
         CROSS APPLY (SELECT CASE WHEN f.DataType = 3
                                  THEN N'MAX(CAST(CASE WHEN x.ColumnDefId = ' + f.I + N' THEN x.' + f.Raw1 + N' END AS tinyint))'
                                  ELSE N'MAX(CASE WHEN x.ColumnDefId = ' + f.I + N' THEN x.' + f.Raw1 + N' END)' END AS AggX,
                             CASE WHEN f.DataType = 3
                                  THEN N'MAX(CAST(CASE WHEN m.Slot = ' + f.N + N' THEN x.' + f.Raw1 + N' END AS tinyint))'
                                  ELSE N'MAX(CASE WHEN m.Slot = ' + f.N + N' THEN x.' + f.Raw1 + N' END)' END AS AggM,
                             CASE WHEN f.DataType = 3
                                  THEN N'MAX(CAST(CASE WHEN fm.Slot = ' + f.N + N' THEN c.' + f.Raw1 + N' END AS tinyint))'
                                  ELSE N'MAX(CASE WHEN fm.Slot = ' + f.N + N' THEN c.' + f.Raw1 + N' END)' END AS AggF) AS a
         -- nvarchar(256): the longest text here has about 160 characters (a cut text would be a broken view).
         CROSS APPLY (SELECT CAST(CASE WHEN f.Routed = 0
                                  THEN CASE WHEN f.DataType = 3 THEN N'CAST(pc.v' + f.N + N' AS bit)' ELSE N'pc.v' + f.N END
                                  WHEN f.RcCol = 1
                                  THEN N'CASE WHEN ' + @owner + N' THEN fam.v' + f.N + N' ELSE pc.v' + f.N + N' END'
                                  -- fx-one-cell-two-numbers: a formula may write into an ENTERED column too. In a year layout its number is the
                                  -- owner's (C#: ForeignColumn.OwnerComputes). area-f-owner-month-once: what lies in the opened month, typed or
                                  -- computed, is never shown, also when the owner is empty or has no table: the page has no such copy either.
                                  WHEN @rc = 1
                                  THEN CASE WHEN f.DataType = 3 THEN N'CAST(' ELSE N'' END
                                       + N'CASE WHEN ' + @owner + N' THEN fam.v' + f.N + N' ELSE pc.v' + f.N + N' END'
                                       + CASE WHEN f.DataType = 3 THEN N' AS bit)' ELSE N'' END
                                  WHEN f.DataType = 3
                                  THEN N'CAST(COALESCE(sc.cv' + f.N + N', fam.v' + f.N + N', pc.v' + f.N + N') AS bit)'
                                  ELSE N'COALESCE(sc.cv' + f.N + N', fam.v' + f.N + N', pc.v' + f.N + N')' END AS nvarchar(256)) AS ValueCol,
                             CASE WHEN f.Routed = 0 THEN N'pc.v' + f.N
                                  WHEN f.RcCol = 1 THEN CAST(N'CASE WHEN ' + @owner + N' THEN fam.v' + f.N + N' ELSE pc.v' + f.N + N' END' AS nvarchar(128))
                                  ELSE N'c' + f.N + N'.ValueNumeric' END AS NumRef,
                             CASE WHEN f.Routed = 0 THEN N'pc.s' + f.N
                                  WHEN f.RcCol = 1 THEN N'CASE WHEN ' + @owner + N' THEN fam.s' + f.N + N' ELSE pc.s' + f.N + N' END'
                                  ELSE N'c' + f.N + N'.ValueString' END AS StrRef) AS e
         -- Q-17.recalc: Calculated (8) - the methodology number (rv), materialised value as fallback; L5b: routed - the owner's (orv).
         CROSS APPLY (SELECT CAST(CASE WHEN f.DataType = 8 AND f.RcCol = 1
                                  THEN N'CASE WHEN ' + @owner + N' THEN COALESCE(orv.rv' + f.N + N', fam.v' + f.N
                                       + N') ELSE COALESCE(' + @rvRef + N'.rv' + f.N + N', pc.v' + f.N + N') END'
                                  WHEN f.DataType = 8 THEN N'COALESCE(' + @rvRef + N'.rv' + f.N + N', ' + e.ValueCol + N')'
                                  ELSE e.ValueCol END AS nvarchar(256)) AS ValueColRv) AS v;

        -- Q-17.slotmap: one map row per column (Mo = month of a routed column or 0 = year anchor; NULL = own cell).
        INSERT INTO @slot (ColumnDefId, Slot, Mo)
        SELECT f.ColId, f.Seq, CASE WHEN f.Routed = 1 THEN CASE WHEN f.IsMonth = 1 THEN f.MonthNo ELSE 0 END END FROM @cf AS f;
        -- Every column goes into pc (@plainCnt); routed month columns need the month owner, non-month ones the year anchor.
        SELECT @n = COUNT(*), @plainCnt = COUNT(*),
               @monthMask = COALESCE(MAX(CASE WHEN f.Routed = 1 AND f.IsMonth = 1 THEN 1 ELSE 0 END), 0),
               @needAnchor = COALESCE(MAX(CASE WHEN f.Routed = 1 AND f.IsMonth = 0 THEN 1 ELSE 0 END), 0)
          FROM @cf AS f;
        -- rpt-wide-view-row-size: does the row fit; if not, the numbers go in blocks (below, once the lists are joined).
        SET @vc = (SELECT f.Seq AS n, f.Raw1 AS w, CAST(CASE WHEN f.Raw1 = N'ValueNumeric' THEN 1 ELSE 0 END AS bit) AS u, f.Routed AS f,
                          CAST(CASE WHEN f.Routed = 1 AND f.RcCol = 0 AND @rc = 0 THEN 1 ELSE 0 END AS bit) AS c, f.HasText AS s, CAST(0 AS bit) AS t,
                          CAST(CASE WHEN f.DataType = 8 THEN 1 ELSE 0 END AS bit) AS r,
                          CAST(CASE WHEN f.DataType = 8 AND f.RcCol = 1 THEN 1 ELSE 0 END AS bit) AS o, CAST(0 AS bit) AS i,
                          CASE WHEN f.Raw1 <> N'ValueNumeric' THEN a.FamAgg END AS fa, CASE WHEN f.Raw1 <> N'ValueNumeric' THEN a.PlainAggS END AS pa,
                          CASE WHEN f.Raw1 <> N'ValueNumeric' THEN a.ScAggS END AS ca, a.RvAgg AS ra
                     FROM @cf AS f JOIN @acc AS a ON a.Seq = f.Seq ORDER BY f.Seq FOR JSON PATH);
        IF EXISTS (SELECT 1 FROM rpt.fn_ViewRowBytes(@vc) AS w WHERE w.Bytes > w.Limit) AND EXISTS (SELECT 1 FROM @cf WHERE Raw1 = N'ValueNumeric')
        BEGIN
            SELECT @blk = 1, @size = w.BlockSize FROM rpt.fn_ViewRowBytes(@vc) AS w;
            UPDATE a SET Sel = rpt.fn_ViewBlockRefs(a.Sel, a.Seq, @size), SelText = rpt.fn_ViewBlockRefs(a.SelText, a.Seq, @size),
                         SelRv = rpt.fn_ViewBlockRefs(a.SelRv, a.Seq, @size), SelTextRv = rpt.fn_ViewBlockRefs(a.SelTextRv, a.Seq, @size)
              FROM @acc AS a JOIN @cf AS f ON f.Seq = a.Seq WHERE f.Raw1 = N'ValueNumeric';
        END
        -- F60: a column that an earlier version does not have is empty in a month approved without it (rpt.fn_LateColumns).
        DELETE FROM @late;
        INSERT INTO @late (Seq, Ids) SELECT f.Seq, f.I FROM @cf AS f JOIN @added AS n ON n.ColumnDefId = f.ColId;
        SET @lateJoin = N'';
        IF EXISTS (SELECT 1 FROM @late)
        BEGIN
            UPDATE a SET Sel = rpt.fn_LateColumnSql(a.Sel, k.Mark), SelText = rpt.fn_LateColumnSql(a.SelText, k.Mark),
                         SelRv = rpt.fn_LateColumnSql(a.SelRv, k.Mark), SelTextRv = rpt.fn_LateColumnSql(a.SelTextRv, k.Mark)
              FROM @acc AS a JOIN (SELECT l.Seq, CONCAT(N'ltc.c', l.Seq) AS Mark FROM @late AS l) AS k ON k.Seq = a.Seq;
            SET @lateJoin = CONCAT(CAST(N'' AS nvarchar(max)), N'
LEFT JOIN (SELECT l.ApprovalStateId', (SELECT CONCAT(N', MAX(CASE WHEN l.ColumnDefId IN (', x.Ids, N') THEN 1 END) AS c', x.Seq) AS [text()]
                                         FROM @late AS x ORDER BY x.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N'
             FROM rpt.fn_LateColumns() AS l
            WHERE l.ColumnDefId IN (', STUFF((SELECT CONCAT(N', ', x.Ids) AS [text()] FROM @late AS x ORDER BY x.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 2, N''), N')
            GROUP BY l.ApprovalStateId) AS ltc ON ltc.ApprovalStateId = a.Id');
        END
        -- ✎ PERF: склеювання фрагментів колонок - один прохід на кожен текст (за Seq). Порожня таблиця - N'' (як ініціалізація вище).
        SELECT @select = COALESCE((SELECT a.Sel AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @selectText = COALESCE((SELECT a.SelText AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @selectRv = COALESCE((SELECT a.SelRv AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @selectTextRv = COALESCE((SELECT a.SelTextRv AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @joins = COALESCE((SELECT a.Joins AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @plainAgg = COALESCE((SELECT a.PlainAgg AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @plainAggS = COALESCE((SELECT a.PlainAggS AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @scAggS = COALESCE((SELECT a.ScAggS AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @famAgg = COALESCE((SELECT a.FamAgg AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @rvIds = COALESCE((SELECT a.RvIds AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @rvAgg = COALESCE((SELECT a.RvAgg AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @rvPack = COALESCE((SELECT a.RvPack AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @rvExprs = COALESCE((SELECT a.RvExprs AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @orvIds = COALESCE((SELECT a.OrvIds AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @orvPack = COALESCE((SELECT a.OrvPack AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @orvExprs = COALESCE((SELECT a.OrvExprs AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @orvStub = COALESCE((SELECT a.OrvStub AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @rcSlots = COALESCE((SELECT a.RcSlots AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N'');
        SET @select = @select + @selectText;
        SET @selectRv = @selectRv + @selectTextRv;   -- AN-147: супутники й у варіанті з rv (Calculated числом методології)
        IF @blk = 1
        BEGIN
            SELECT @famAgg = CASE WHEN @famAgg = N'' THEN N'' ELSE b.FamIn END, @plainAggS = b.PcIn, @scAggS = CASE WHEN @scAggS = N'' THEN N'' ELSE b.ScIn END,
                   @rvPack = CASE WHEN @rvPack = N'' THEN N'' ELSE b.RvIn END, @rvExprs = b.RvRow, @rvAgg = COALESCE(b.RvOne, N''),
                   @orvPack = CASE WHEN @orvPack = N'' THEN N'' ELSE b.OrvIn END, @orvExprs = b.OrvOut,
                   @orvStub = COALESCE(b.OrvNone, N''),
                   @famHead = N'SELECT k.ProjectId, k.DocumentId, k.Yr, k.RowKey' + b.FamOut + N' FROM (',
                   @famTail = N', (fm.Slot - 1) / ' + CAST(@size AS nvarchar(3)) + N') AS k GROUP BY k.ProjectId, k.DocumentId, k.Yr, k.RowKey',
                   @pcHead = N'SELECT ' + STUFF(b.PcOut, 1, 2, N'') + N' FROM (', @pcTail = N' GROUP BY (m.Slot - 1) / ' + CAST(@size AS nvarchar(3)) + N') AS k',
                   @scHead = N'SELECT ' + STUFF(b.ScOut, 1, 2, N'') + N' FROM (',
                   @rvHead = N'SELECT k.SourceRowKey' + b.RvOut + N' FROM (', @rvTail = N', (vm.Slot - 1) / ' + CAST(@size AS nvarchar(3)) + N') AS k GROUP BY k.SourceRowKey',
                   @orvTail = N', (q.Slot - 1) / ' + CAST(@size AS nvarchar(3)), @orvEnd = N' GROUP BY k.ProjectId, k.DocumentId, k.Yr, k.SourceRowKey', @blk = 1
              FROM rpt.fn_ViewBlockLists(@vc, @size) AS b;
            -- HASH: the numbers of an instance look their blocks up in one reading of the map; a seek for each number read the map 11 520 times
            -- where there are 96 instances of 120 numbers (ReportViewLandShapeTests).
            SET @rvSlot = N'
                  INNER HASH JOIN rpt.ViewSlot AS vm ON vm.ViewName = ' + @vnLit + N' AND vm.ColumnDefId = q.ColumnDefId';
        END

        -- Q-17.7: приєднання власників — по одному екземпляру/рядку на потрібний місяць і на якір.
        -- Усі з'єднання — по ключах: UQ_TableInstance (PeriodKey, DocumentId, TableDefId) і UQ_TableRow_Key
        -- (PeriodKey, TableInstanceId, RowKey), обидва вирівняні по ps_ByPeriodKey; без підзапитів на рядок
        -- (якір — похідна таблиця по doc.Period, обчислюється один раз на запит). Лише Monthly-проєкти:
        -- у квартальних/річних ключ Year*100+Sequence означає не місяць.
        -- Q-17.slotmap: вʼюха з маршрутизованими колонками читає мапу слотів rpt.ViewSlot (pc, sc, fam); решта - як була.
        SET @useSlots = CASE WHEN @monthMask <> 0 OR @needAnchor = 1 OR @blk = 1 THEN 1 ELSE 0 END;
        -- AN-163 (Land T3_00 1.0.14.0, Аудит-2 10.11: 7-19,6 с при бюджеті 5 с): pc/sc читають комірки рядка ЛИШЕ seek-ом по ОБОХ
        -- ключах (PeriodKey, TableRowId) кластерного індексу (id 1, ім'я не потрібне). Без підказки план, складений на іншому
        -- документі (параметри sp_executesql/SSRS), seek-ав лише PeriodKey і на КОЖЕН рядок перечитував усю партицію періоду:
        -- CellValue 588 виконань / 2,07 млн читань на 788 рядків (з підказкою - 788 / 3 688), CPU 55 с при DOP 12.
        IF @plainCnt > 0
        BEGIN
            SET @joins = @joins + CASE WHEN @useSlots = 1 THEN N'
OUTER APPLY (' + @pcHead + N'SELECT ' + STUFF(@plainAggS, 1, 2, N'') + N' FROM doc.CellValue AS x WITH (FORCESEEK (1 (PeriodKey, TableRowId))) INNER LOOP JOIN rpt.ViewSlot AS m ON m.ViewName = ' + @vnLit
                + N' AND m.ColumnDefId = x.ColumnDefId WHERE x.PeriodKey = r.PeriodKey AND x.TableRowId = r.Id' + @pcTail + N') AS pc' ELSE N'
OUTER APPLY (SELECT ' + STUFF(@plainAgg, 1, 2, N'') + N' FROM doc.CellValue AS x WITH (FORCESEEK (1 (PeriodKey, TableRowId))) WHERE x.PeriodKey = r.PeriodKey AND x.TableRowId = r.Id) AS pc' END;
            SET @extra = @extra + 1 - @plainCnt + @useSlots;   -- pc замість c<n> на кожну нероутовану колонку (+ мапа слотів)
        END

        IF @monthMask <> 0 OR @needAnchor = 1
        BEGIN
            -- Q-17.perf2 (Аудит-2 на 24147ebd4; синтетика за формою Land, 480 екземплярів): власники читалися ланцюжком НА РЯДОК (ow<m> -
            -- seek TableRow + om<m> - діапазон CellValue, x12 місяців + якір = ~100 читань і ~26 seek-ів TableRow на рядок), причому той самий
            -- рядок власника перечитувався для кожного з 12 періодів родини. Тепер значення власників (місячні - з екземпляра свого місяця,
            -- введені не-місячні - з якоря року) збираються ОДИН раз НАБОРОМ по (документ, рік, RowKey): один прохід
            -- doc.TableInstance -> doc.TableRow -> doc.CellValue таблиці з умовною агрегацією (MAX(CASE ColumnDefId і місяць/якір)) і
            -- приєднуються до рядків хеш-зʼєднанням (ліворуч лише ti, r, d, p, a - вузький потік). Семантика та сама: немає екземпляра/
            -- рядка власника/комірки - NULL; PeriodKind <> 0 - так само NULL (умова в ON).
            SET @extra = @extra + 6;   -- oi, od, pa (doc.Period), ow, x у похідній + її доступ
            -- Q-17.perf3: у агрегацію йдуть лише комірки власників (мапа fm, хеш-зʼєднання; умова Mo > 0 - місяць екземпляра,
            -- Mo = 0 - якір року), колонку вибирає слот fm.n.
            -- Q-17.slotmap: мапа fm - рядки rpt.ViewSlot цієї вʼюхи з Mo IS NOT NULL (замість inline VALUES; та сама умова власника).
            SET @extra = @extra + 1;   -- fm (rpt.ViewSlot)
            -- F252: both seeks are forced, here and in the stable view. The server takes the average rows of an instance in the whole database for ours:
            -- where other tables are large it read every row and cell of the database once, to keep the few of this table.
            SET @ownerRows = N'
LEFT HASH JOIN (' + @famHead + N'SELECT c.ProjectId, c.DocumentId, c.Yr, c.RowKey' + @famAgg + N'
                  FROM rpt.ViewSlot AS fm
                  INNER HASH JOIN (SELECT od.ProjectId, oi.DocumentId, oi.PeriodKey / 100 AS Yr, oi.PeriodKey, pa.AnchorKey, ow.RowKey, x.ColumnDefId,
                                          x.ValueString, x.ValueNumeric, x.ValueDate, x.ValueBool, x.ValueRegistryEntryId, x.ValueUnitId
                                     FROM doc.TableInstance AS oi
                                     JOIN doc.Document AS od ON od.Id = oi.DocumentId
                                     LEFT JOIN (SELECT ProjectId, PeriodKey / 100 AS Yr, MIN(PeriodKey) AS AnchorKey
                                                  FROM doc.Period GROUP BY ProjectId, PeriodKey / 100) AS pa
                                            ON pa.ProjectId = od.ProjectId AND pa.Yr = oi.PeriodKey / 100
                                     JOIN doc.TableRow AS ow WITH (FORCESEEK) ON ow.PeriodKey = oi.PeriodKey AND ow.TableInstanceId = oi.Id AND ow.IsDeleted = 0
                                     JOIN doc.CellValue AS x WITH (FORCESEEK (1 (PeriodKey, TableRowId))) ON x.PeriodKey = ow.PeriodKey AND x.TableRowId = ow.Id
                                    WHERE oi.TableDefId = ' + CAST(@id AS nvarchar(10))
                -- ✎ L5: з маршрутизованими обчислюваними власник - лише ОРИГІНАЛ аркуша (MonthRoutedCellStore: OriginalOnly), рядки копії
                -- з тим самим RowKey не змішуються з ним у MAX. Без них текст як до L5. fx-one-cell-two-numbers: the same for a year layout
                -- with entered columns only.
                + CASE WHEN @rcSlots <> N'' OR @rc = 1 THEN N' AND oi.SheetCopyId IS NULL' ELSE N'' END + N') AS c
                          ON c.ColumnDefId = fm.ColumnDefId
                         AND ((fm.Mo > 0 AND c.PeriodKey % 100 = fm.Mo) OR (fm.Mo = 0 AND c.PeriodKey = c.AnchorKey))
                 WHERE fm.ViewName = ' + @vnLit + N' AND fm.Mo IS NOT NULL
                 GROUP BY c.ProjectId, c.DocumentId, c.Yr, c.RowKey' + @famTail + N') AS fam
       ON p.PeriodKind = 0 AND fam.ProjectId = d.ProjectId AND fam.DocumentId = ti.DocumentId AND fam.Yr = ti.PeriodKey / 100 AND fam.RowKey = r.RowKey';
            -- Власна обчислена (sc) - OUTER APPLY з умовною агрегацією (B1) лише по обчислених комірках МАРШРУТИЗОВАНИХ колонок
            -- (seek мапи по (вʼюха, ColumnDefId) з Mo IS NOT NULL): обчислені Formula/Calculated у агрегацію більше не йдуть
            -- (Land T9_04: 3 448 обчислених комірок екземпляра x ~150 CASE, із них маршрутизованих - 0). Власна копія - у pc.
            -- ✎ L5: слоти маршрутизованих обчислюваних (@rcSlots) sc не сканує; немає жодної введеної маршрутизованої колонки
            -- (@scAggS порожній) - apply sc немає зовсім (STUFF(N'') дав би NULL - і NULL-текст усієї вʼюхи).
            SET @ownerCells = N'';
            IF @scAggS <> N''
            BEGIN
                SET @extra = @extra + 2;   -- sc + його мапа
                SET @ownerCells = N'
OUTER APPLY (' + @scHead + N'SELECT ' + STUFF(@scAggS, 1, 2, N'') + N' FROM doc.CellValue AS x WITH (FORCESEEK (1 (PeriodKey, TableRowId))) INNER LOOP JOIN rpt.ViewSlot AS m ON m.ViewName = ' + @vnLit
                    + N' AND m.ColumnDefId = x.ColumnDefId AND m.Mo IS NOT NULL'
                    + CASE WHEN @rcSlots <> N'' THEN N' AND m.Slot NOT IN (' + STUFF(@rcSlots, 1, 1, N'') + N')' ELSE N'' END
                    + N' WHERE x.PeriodKey = r.PeriodKey AND x.TableRowId = r.Id AND x.IsCalculated = 1' + @pcTail + N') AS sc';
            END

            -- Порядок: приєднання власників-рядків ідуть ДО комірок власників; власні копії нероутованих колонок (c<n>) - між ними.
            SET @joins = @ownerRows + @joins + @ownerCells;
        END

        -- ⛔ Q-17.recalc (Аудит-2, Land-заміри): зріз API віддає колонку Calculated числом методології
        -- (`CalculatedCellOverlay`: calc.CalculationResult за активною прив'язкою cfg.CalculationBinding), а doc.CellValue її
        -- не містить, тож вʼюха показувала NULL. Той самий відбір, що в зрізі, - ОДИН OUTER APPLY rv на рядок для всіх таких колонок:
        --   * результати АКТУАЛЬНИХ прогонів документа (ReadCurrentAsync: власний документний прогін має перевагу над
        --     проєктним, якщо він є для цього періоду) за документом, періодом екземпляра й RowKey рядка;
        --   * вихід = OutputCode прив'язки, версія - будь-яка версія методології прив'язки;
        --   * результат екземпляра цього рядка точніший за результат без екземпляра (D-401); решта екземплярів ігноруються;
        --   * предикат MatchJson (`{}` - уся таблиця; інакше всі пари "ColumnDefId": "текст" мусять збігтися з комірками
        --     рядка - MethodologyRuleMatcher);
        --   * кілька прив'язок на колонку - виграє найбільший Id; різні речовини сумуються, а розбіжні значення однієї
        --     речовини дають NULL (TryCombine).
        -- Прив'язки читаються під час запиту (не під час генерації), тож нова прив'язка діє без перегенерації вʼюх.
        -- Лише колонки Calculated; решта (введені, Formula) - як було. Матеріалізоване значення doc.CellValue лишається запасним.
        -- Ціна: +8 таблиць у запиті (лічильник нижче); не вміщається в ліміт - apply не додається, вʼюха як до Q-17.recalc.
        -- Q-17.perf (Аудит-2 p66, Land: T3_00 rv ~107 з 130 с; діагноз 002c19cbd): OUTER APPLY на РЯДОК x прив'язку читав
        -- IX_CalculationResult_Lookup (SourceRowKey лише residual) -> key lookup PK -> CalculationRun для КОЖНОГО результату, 88 % з них -
        -- Superseded-прогони (ціна росте з кожним перерахунком). Тепер результати збираються ОДИН раз на ЕКЗЕМПЛЯР (ведучий набір
        -- ti -> CROSS APPLY): спершу АКТУАЛЬНІ прогони (ru, UX_CalculationRun_Current), далі seek IX_CalculationResult_DocRun
        -- (PeriodKey, DocumentId, CalculationRunId) - як у CalculationResultStore.ReadCurrentAsync, - прив'язки таблиці, і групування
        -- за SourceRowKey; рядки таблиці приєднуються до цього набору хеш-зʼєднанням (лівий потік вузький: лише рядки екземпляра).
        -- Семантика та сама (власний екземпляр > загальний ПО ПРИВ'ЯЗЦІ, TryCombine, найбільший Id прив'язки, документний
        -- прогін > проєктний). Значення колонок Calculated - колонки rv<n> джерела рядків r. Предикат MatchJson залежить від комірок
        -- рядка й набором не виражається: якщо в таблиці Є активна прив'язка з предикатом (на момент генерації), лишається
        -- посередній apply на рядок нижче (ізольована гілка); прив'язка з предикатом, додана ПІСЛЯ генерації, набором ігнорується
        -- до перегенерації (старт застосунку і публікація шаблону перегенерують вʼюхи). Ціна: +7 таблиць у запиті.
        -- Q-17.rvshape: runs-driven read. A result lives in the partition of its RUN's period (CalculationResultStore: periodKey = run.PeriodKey),
        -- so runs are restricted to ti.PeriodKey and the join ru -> cr is forced to LOOP: the optimizer then seeks IX_CalculationResult_DocRun on all
        -- THREE key columns (PeriodKey, DocumentId, CalculationRunId) and reads only the rows of the Current runs. Without the hint the plan seeks
        -- (PeriodKey, DocumentId) and filters the run above the seek, i.e. reads every Superseded run of the document-period (Land: 4.47 M rows).
        -- ✎ L5b (D-544): числа прогонів ВЛАСНИКІВ маршрутизованих Calculated (orv) - ОДИН раз НАБОРОМ по (документ, рік, RowKey), як fam:
        -- екземпляр-оригінал таблиці у періоді-власнику (мапа слотів fm: Mo = місяць екземпляра або 0 = якір року) -> АКТУАЛЬНИЙ прогін ЦЬОГО
        -- періоду (документний > проєктний, правило ReadCurrentAsync / EffectiveRuns) -> результати партиції періоду цього прогону для
        -- прив'язок колонки ({} - уся таблиця). «Свій» > загальний (D-401), TryCombine і найбільший Id прив'язки - як у rv. Рядки без
        -- маршрутизації (не-місячний проєкт, копія аркуша) orv не читають (умова в ON). Ціна: +9 таблиць; не вміщається в ліміт 250 -
        -- orv замінює заглушка NULL (лишається матеріалізоване значення власника).
        -- The ORDER is part of the text: LEFT HASH JOIN makes SQL Server join everything as it is written. The results of the run come first, by
        -- (period, document, run), and only then the bindings with their places: with the bindings first the same results were read again
        -- for every binding and month (perf-report-view-own-run-join). ProjectId is carried up and joined, so that a read of one project
        -- reaches this set; a month cannot, because every row shows all months of its year.
        -- With a condition (@rvPred = 1) the set also reads the condition's cells: +10 tables (rpt.fn_OwnerConditionSql).
        -- The NULL stand-in never reaches a report: with month routing every column is read by the one apply pc (@plainCnt = @n, so @n goes out of
        -- the sum), and what is left does not grow with the number of columns.
        SET @orvOn = CASE WHEN @orvPack <> N'' AND @rvIds <> N''
                                AND @n + @extra + CASE WHEN @rvPred = 0 THEN 7 + 9 ELSE 8 + 19 END <= 250 THEN 1 ELSE 0 END;
        IF @orvOn = 1
            SET @orvText = N'
LEFT HASH JOIN (SELECT k.ProjectId, k.DocumentId, k.Yr, k.SourceRowKey' + @orvExprs + N'
                  FROM (SELECT q.ProjectId, q.DocumentId, q.Yr, q.SourceRowKey' + @orvPack + N'
                          FROM (SELECT t.ProjectId, t.DocumentId, t.Yr, t.SourceRowKey, t.Slot,
                                       CAST(t.BindingId AS binary(4)) + CAST(CASE WHEN t.Total IS NULL THEN 0 ELSE 1 END AS binary(1))
                                       + CAST(COALESCE(t.Total, 0) AS binary(20)) AS Pack
                                  FROM (SELECT g.ProjectId, g.DocumentId, g.Yr, g.SourceRowKey, g.BindingId, g.Slot,
                                               CASE WHEN MAX(g.Own) = 1
                                                    THEN CASE WHEN MAX(CASE WHEN g.Own = 1 THEN g.Amb END) = 1 THEN NULL ELSE SUM(CASE WHEN g.Own = 1 THEN g.SubTotal END) END
                                                    ELSE CASE WHEN MAX(CASE WHEN g.Own = 0 THEN g.Amb END) = 1 THEN NULL ELSE SUM(CASE WHEN g.Own = 0 THEN g.SubTotal END) END
                                               END AS Total
                                          FROM (SELECT u.ProjectId, u.DocumentId, u.Yr, u.SourceRowKey, u.BindingId, u.Slot, u.Own, MIN(u.Value) AS SubTotal,
                                                       CASE WHEN MIN(u.Value) <> MAX(u.Value) OR MIN(u.UnitId) <> MAX(u.UnitId) THEN 1 ELSE 0 END AS Amb
                                                  FROM (SELECT od.ProjectId, oi.DocumentId, oi.PeriodKey / 100 AS Yr, cr.SourceRowKey, b.Id AS BindingId, b.Slot,
                                                               cr.SubstanceEntryId, cr.Value, cr.UnitId,
                                                               CASE WHEN cr.TableInstanceId IS NULL THEN 0 ELSE 1 END AS Own
                                                          FROM doc.TableInstance AS oi
                                                          JOIN doc.Document AS od ON od.Id = oi.DocumentId
                                                          LEFT JOIN (SELECT ProjectId, PeriodKey / 100 AS Yr, MIN(PeriodKey) AS AnchorKey
                                                                       FROM doc.Period GROUP BY ProjectId, PeriodKey / 100) AS pa
                                                                 ON pa.ProjectId = od.ProjectId AND pa.Yr = oi.PeriodKey / 100' + @ownerState + N'
                                                          JOIN {RUN} AS ru ON ru.ProjectId = od.ProjectId AND ru.Status = N''Current'' AND ru.PeriodKey = oi.PeriodKey
                                                               AND (ru.DocumentId = od.Id
                                                                    OR (ru.DocumentId IS NULL AND NOT EXISTS (SELECT 1 FROM {RUN} AS ru2
                                                                         WHERE ru2.ProjectId = od.ProjectId AND ru2.Status = N''Current''
                                                                           AND ru2.DocumentId = od.Id AND ru2.PeriodKey = oi.PeriodKey)))
                                                          INNER LOOP JOIN {CR} AS cr ON cr.PeriodKey = oi.PeriodKey AND cr.DocumentId = od.Id AND cr.CalculationRunId = ru.Id
                                                               AND (cr.TableInstanceId = oi.Id OR cr.TableInstanceId IS NULL)
                                                          INNER HASH JOIN (SELECT bb.Id, bb.ColumnDefId, bb.OutputCode, bb.SetId, mv.Id AS MvId, fm.Slot, fm.Mo{BPKcol}' + CASE WHEN @rvPred = 1 THEN rpt.fn_OwnerConditionSql('N', NULL, NULL) ELSE N'' END + N'
                                                                  FROM {BND} AS bb
                                                                  JOIN rpt.ViewSlot AS fm ON fm.ViewName = ' + @vnLit + N' AND fm.ColumnDefId = bb.ColumnDefId AND fm.Mo IS NOT NULL
                                                                  INNER HASH JOIN calc.MethodologyVersion AS mv ON mv.MethodologyId = bb.MethodologyId
                                                                 WHERE bb.IsActive = 1 AND bb.TableDefId = ' + CAST(@id AS nvarchar(10)) + N' AND bb.ColumnDefId IN (' + STUFF(@orvIds, 1, 2, N'') + N')' + CASE WHEN @rvPred = 1 THEN N'' ELSE N'
                                                                   AND REPLACE(bb.MatchJson, CHAR(32), N'''') = N''{}''' END + N') AS b
                                                               ON b.MvId = cr.MethodologyVersionId AND b.OutputCode = cr.OutputCode AND b.SetId = ' + REPLACE(REPLACE(@held, N'a.ApprovedBindingSetId', N'oa.ApprovedBindingSetId'), N'ti.TableDefId', N'oi.TableDefId') + N'{BPKoi}
                                                               AND ((b.Mo > 0 AND oi.PeriodKey % 100 = b.Mo) OR (b.Mo = 0 AND oi.PeriodKey = pa.AnchorKey))'
                    + CASE WHEN @rvPred = 1 THEN rpt.fn_OwnerConditionSql('JOIN', CAST(@id AS nvarchar(10)), STUFF(@orvIds, 1, 2, N'')) ELSE N'' END + N'
                                                         WHERE oi.TableDefId = ' + CAST(@id AS nvarchar(10)) + N' AND oi.SheetCopyId IS NULL' + CASE WHEN @rvPred = 1 THEN rpt.fn_OwnerConditionSql('WHERE', NULL, NULL) ELSE N'' END + N') AS u
                                                 GROUP BY u.ProjectId, u.DocumentId, u.Yr, u.SourceRowKey, u.BindingId, u.Slot, u.Own, u.SubstanceEntryId) AS g
                                         GROUP BY g.ProjectId, g.DocumentId, g.Yr, g.SourceRowKey, g.BindingId, g.Slot) AS t) AS q
                         GROUP BY q.ProjectId, q.DocumentId, q.Yr, q.SourceRowKey' + @orvTail + N') AS k' + @orvEnd + N') AS orv
       ON ' + @owner + N' AND orv.ProjectId = d.ProjectId AND orv.DocumentId = ti.DocumentId AND orv.Yr = ti.PeriodKey / 100 AND orv.SourceRowKey = r.RowKey';

        -- The versions of the methodologies are asked for once per table instance. A search for each binding cost two pages: 40 an instance with twenty
        -- columns, a quarter of the whole report. With ten columns or more their index, a few pages, is read once instead.
        IF @rvIds <> N'' AND @rvPred = 0 AND @n + @extra + 7 <= 250
        BEGIN
            SET @rowApply = N'
CROSS APPLY (SELECT r0.Id, r0.RowKey, r0.Ordinal, r0.PeriodKey' + @rvExprs + N'
             FROM doc.TableRow AS r0
             LEFT HASH JOIN (' + @rvHead + N'SELECT q.SourceRowKey' + @rvPack + N'
                  FROM (SELECT t.SourceRowKey, t.ColumnDefId,
                               CAST(t.BindingId AS binary(4)) + CAST(CASE WHEN t.Total IS NULL THEN 0 ELSE 1 END AS binary(1))
                               + CAST(COALESCE(t.Total, 0) AS binary(20)) AS Pack
                        FROM (SELECT g.SourceRowKey, g.BindingId, g.ColumnDefId,
                                     CASE WHEN MAX(g.Own) = 1
                                          THEN CASE WHEN MAX(CASE WHEN g.Own = 1 THEN g.Amb END) = 1 THEN NULL ELSE SUM(CASE WHEN g.Own = 1 THEN g.SubTotal END) END
                                          ELSE CASE WHEN MAX(CASE WHEN g.Own = 0 THEN g.Amb END) = 1 THEN NULL ELSE SUM(CASE WHEN g.Own = 0 THEN g.SubTotal END) END
                                     END AS Total
                              FROM (SELECT u.SourceRowKey, u.BindingId, u.ColumnDefId, u.Own, MIN(u.Value) AS SubTotal,
                                           CASE WHEN MIN(u.Value) <> MAX(u.Value) OR MIN(u.UnitId) <> MAX(u.UnitId) THEN 1 ELSE 0 END AS Amb
                                    FROM (SELECT cr.SourceRowKey, b.Id AS BindingId, b.ColumnDefId, cr.SubstanceEntryId, cr.Value, cr.UnitId,
                                                 CASE WHEN cr.TableInstanceId IS NULL THEN 0 ELSE 1 END AS Own
                                          FROM {RUN} AS ru
                                          INNER LOOP JOIN {CR} AS cr ON cr.PeriodKey = ti.PeriodKey AND cr.DocumentId = d.Id AND cr.CalculationRunId = ru.Id
                                          INNER HASH JOIN (SELECT bb.Id, bb.ColumnDefId, bb.OutputCode, mv.Id AS MvId
                                                             FROM {BND} AS bb
                                                             ' + CASE WHEN (SELECT COUNT(*) FROM @acc AS a WHERE a.RvIds <> N'') >= 10 THEN N'INNER HASH ' ELSE N'' END
                + N'JOIN calc.MethodologyVersion AS mv ON mv.MethodologyId = bb.MethodologyId
                                                            WHERE bb.IsActive = 1 AND bb.SetId = ' + @held + N'{BPKbb} AND bb.TableDefId = ' + CAST(@id AS nvarchar(10)) + N' AND bb.ColumnDefId IN (' + STUFF(@rvIds, 1, 2, N'') + N')
                                                              AND REPLACE(bb.MatchJson, CHAR(32), N'''') = N''{}'') AS b
                                               ON b.MvId = cr.MethodologyVersionId AND b.OutputCode = cr.OutputCode
                                          WHERE ru.ProjectId = d.ProjectId AND ru.Status = N''Current'' AND ru.PeriodKey = ti.PeriodKey
                                            AND (ru.DocumentId = d.Id
                                                 OR (ru.DocumentId IS NULL AND NOT EXISTS (SELECT 1 FROM {RUN} AS ru2
                                                      WHERE ru2.ProjectId = d.ProjectId AND ru2.Status = N''Current''
                                                        AND ru2.DocumentId = d.Id AND ru2.PeriodKey = ti.PeriodKey)))
                                            AND (cr.TableInstanceId = ti.Id
 OR cr.TableInstanceId IS NULL)'
                -- Every calculated column routed: a row of a year sheet takes orv, so the run of the month looked at is not read for it.
                + CASE WHEN @rvIds = @orvIds THEN N' AND NOT (' + @owner + N')' ELSE N'' END + N') AS u
                                    GROUP BY u.SourceRowKey, u.BindingId, u.ColumnDefId, u.Own, u.SubstanceEntryId) AS g
                              GROUP BY g.SourceRowKey, g.BindingId, g.ColumnDefId) AS t) AS q' + @rvSlot + N'
                  GROUP BY q.SourceRowKey' + @rvTail + N') AS rvx ON rvx.SourceRowKey = r0.RowKey
             WHERE r0.PeriodKey = ti.PeriodKey AND r0.TableInstanceId = ti.Id AND r0.IsDeleted = 0) AS r';
            SET @select = @selectRv;
            SET @extra = @extra + 7;
            -- ✎ L5b: orv (або заглушка NULL поза ліміту) - лише коли є маршрутизовані Calculated; інакше текст як до L5.
            IF @orvPack <> N''
            BEGIN
                SET @joins = @joins + CASE WHEN @orvOn = 1 THEN @orvText ELSE N'
CROSS APPLY (SELECT ' + STUFF(@orvStub, 1, 2, N'') + N') AS orv' END;
                SET @extra = @extra + CASE WHEN @orvOn = 1 THEN 9 ELSE 0 END;
            END
        END
        ELSE IF @rvIds <> N'' AND @rvPred = 1 AND @n + @extra + 8 <= 250
        BEGIN
            SET @rvApply = N'
OUTER APPLY (SELECT ' + STUFF(@rvAgg, 1, 2, N'') + N'
             FROM (SELECT t.ColumnDefId, RIGHT(N''0000000000'' + CAST(t.BindingId AS nvarchar(10)), 10) + COALESCE(CONVERT(nvarchar(60), t.Total), N''N'') AS Pack
                   FROM (SELECT g.BindingId, g.ColumnDefId,
                                CASE WHEN MAX(g.Own) = 1
                                     THEN CASE WHEN MAX(CASE WHEN g.Own = 1 THEN g.Amb END) = 1 THEN NULL ELSE SUM(CASE WHEN g.Own = 1 THEN g.SubTotal END) END
                                     ELSE CASE WHEN MAX(CASE WHEN g.Own = 0 THEN g.Amb END) = 1 THEN NULL ELSE SUM(CASE WHEN g.Own = 0 THEN g.SubTotal END) END
                                END AS Total
                         FROM (SELECT u.BindingId, u.ColumnDefId, u.Own, MIN(u.Value) AS SubTotal,
                                      CASE WHEN MIN(u.Value) <> MAX(u.Value) OR MIN(u.UnitId) <> MAX(u.UnitId) THEN 1 ELSE 0 END AS Amb
                               FROM (SELECT b.Id AS BindingId, b.ColumnDefId, cr.SubstanceEntryId, cr.Value, cr.UnitId,
                                            CASE WHEN cr.TableInstanceId IS NULL THEN 0 ELSE 1 END AS Own
                                     FROM {BND} AS b
                                     JOIN calc.MethodologyVersion AS mv ON mv.MethodologyId = b.MethodologyId
                                     JOIN {CR} AS cr ON cr.PeriodKey = ti.PeriodKey AND cr.DocumentId = d.Id
                                          AND cr.MethodologyVersionId = mv.Id AND cr.OutputCode = b.OutputCode AND cr.SourceRowKey = r.RowKey
                                     JOIN (SELECT ru.Id FROM {RUN} AS ru
                                            WHERE ru.ProjectId = d.ProjectId AND ru.Status = N''Current'' AND ru.PeriodKey = ti.PeriodKey
                                              AND (ru.DocumentId = d.Id
                                                   OR (ru.DocumentId IS NULL AND NOT EXISTS (SELECT 1 FROM {RUN} AS ru2
                                                        WHERE ru2.ProjectId = d.ProjectId AND ru2.Status = N''Current''
                                                          AND ru2.DocumentId = d.Id AND ru2.PeriodKey = ti.PeriodKey)))) AS rr
                                          ON rr.Id = cr.CalculationRunId
                                     WHERE b.IsActive = 1 AND b.SetId = ' + @held + N'{BPKb} AND b.TableDefId = ' + CAST(@id AS nvarchar(10)) + N' AND b.ColumnDefId IN (' + STUFF(@rvIds, 1, 2, N'') + N')
                                       AND (cr.TableInstanceId = ti.Id OR cr.TableInstanceId IS NULL)';
            -- Every calculated column routed: a row of a year sheet takes orv, so the run of the month looked at is not read for it.
            IF @rvIds = @orvIds
                SET @rvApply = @rvApply + N' AND NOT (' + @owner + N')';
            SET @rvApply = @rvApply + N'
                                       AND (REPLACE(b.MatchJson, CHAR(32), N'''') = N''{}''
                                            OR (ISJSON(b.MatchJson) = 1 AND LEFT(LTRIM(b.MatchJson), 1) = N''{''
                                                AND NOT EXISTS (SELECT 1 FROM OPENJSON(CASE WHEN ISJSON(b.MatchJson) = 1 THEN b.MatchJson ELSE N''{}'' END) AS j
                                                     WHERE NOT EXISTS (SELECT 1 FROM doc.CellValue AS m
                                                          WHERE m.PeriodKey = r.PeriodKey AND m.TableRowId = r.Id
                                                            AND CAST(m.ColumnDefId AS nvarchar(20)) = j.[key] COLLATE Latin1_General_BIN2
                                                            AND COALESCE(m.ValueString, CONVERT(nvarchar(64), m.ValueNumeric), CONVERT(nvarchar(20), m.ValueRegistryEntryId),
                                                                         CASE m.ValueBool WHEN 1 THEN N''True'' WHEN 0 THEN N''False'' END) COLLATE Latin1_General_BIN2
                                                              = CASE WHEN j.[type] = 3 THEN CASE j.[value] WHEN N''true'' THEN N''True'' ELSE N''False'' END ELSE j.[value] END COLLATE Latin1_General_BIN2))))) AS u
                               GROUP BY u.BindingId, u.ColumnDefId, u.Own, u.SubstanceEntryId) AS g
                         GROUP BY g.BindingId, g.ColumnDefId) AS t) AS q) AS rv';
            SET @joins = @joins + @rvApply;
            -- A calculated column of a year layout takes the owner month's number, with or without a condition, as the grid does.
            IF @orvPack <> N''
            BEGIN
                SET @joins = @joins + CASE WHEN @orvOn = 1 THEN @orvText ELSE N'
CROSS APPLY (SELECT ' + STUFF(@orvStub, 1, 2, N'') + N') AS orv' END;
                SET @extra = @extra + CASE WHEN @orvOn = 1 THEN 19 ELSE 0 END;
            END
            SET @select = @selectRv;
            SET @extra = @extra + 8;
        END

        -- ⚠ Колонки — у порядку `Id`, а не `Ordinal`: `Ordinal` — лише
        -- відображення (D-17), і перестановка колонок у новій версії не має
        -- міняти порядок колонок уже опублікованої вʼюхи. Ліміт SQL Server —
        -- 256 таблиць у запиті: 5 службових + по одній на колонку.
        -- Q-17.7: у MonthsInColumns кожна введена колонка додає ще одну таблицю (комірка власника), плюс
        -- екземпляр+рядок на потрібний місяць і якір (@extra) — ліміт той самий, лічильник більший.
        -- ✎ P5: межа гарячої вʼюхи - як до P5 (лічильник архівної гілки іде в суму нижче).
        -- ✎ F-9: без маршрутизації межа - та сама, що до форми pc (по таблиці на колонку): контракт ширини вʼюхи (250 колонок
        -- приймається, 251 - 50422) не змінюється, хоча pc читає всі колонки однією таблицею.
        SET @limExtra = @extra + CASE WHEN @mr = 0 AND @plainCnt > 0 THEN @plainCnt - 1 ELSE 0 END;
        IF @n + @limExtra > 250
        BEGIN
            -- ⚠ Не THROW тут: на старті (виклик без параметра) одна задовга
            -- таблиця не має лишати без вʼюх усі інші. Помилка — наприкінці.
            -- ⚠ У повідомленні — заголовок (шаблон, версія, аркуш, таблиця): його
            -- читає /health/ready і журнал публікації, там голий Id нічого не каже.
            SET @failure = COALESCE(@failure, CONCAT(N'rpt.usp_GenerateTemplateViews: ', @header, N' (таблиця ', @id,
                                  N') має ', @n, N' колонок',
                                  CASE WHEN @limExtra <> 0 THEN CONCAT(N' (з приєднаннями власників значень — ', @n + @limExtra, N' таблиць у запиті)') ELSE N'' END,
                                  N', вʼюха вміщує щонайбільше 250.'));
            INSERT INTO @bad (TemplateVersionId) VALUES (@tvId);
            GOTO next_table;
        END

        -- Q-17.perf: ведучий набір - екземпляри (ti, d, p); власники-місяці (oim) і результати методологій (rv) рахуються ОДИН раз
        -- на екземпляр, а рядки таблиці йдуть слідом (JOIN або CROSS APPLY з колонками rv<n>). Без цього (прапор вимкнено,
        -- Calculated немає) текст FROM лишається таким, як був.
        -- Q-17.perf2 (Аудит-2: seek calc.CalculationResult торкається 3-12 із 25 партицій навіть з предикатом _PeriodKey): коли рядки йдуть
        -- CROSS APPLY (r - похідна apply на екземпляр), предикат _PeriodKey на r.PeriodKey не потрапляє в екземпляр ti (apply рахується для
        -- КОЖНОГО екземпляра документа), тож seek по партиціях виконується для всіх періодів. _PeriodKey береться з ti.PeriodKey (те саме
        -- значення: r.PeriodKey = ti.PeriodKey) - тоді предикат відсікає екземпляри ДО apply, а cr.PeriodKey = ti.PeriodKey - відсічка партицій.
        SET @pkExpr = CASE WHEN @rowApply = N'' THEN N'r.PeriodKey' ELSE N'ti.PeriodKey' END;
        SET @fromSql = CASE WHEN @rowApply = N'' AND @tiAp = N'' AND @joins NOT LIKE N'% HASH JOIN %' AND @joins NOT LIKE N'% LOOP JOIN %' THEN N'FROM doc.TableInstance AS ti
JOIN doc.TableRow      AS r ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id AND r.IsDeleted = 0
JOIN doc.Document      AS d ON d.Id = ti.DocumentId
JOIN doc.Project       AS p ON p.Id = d.ProjectId' + @stateJoin
            ELSE N'FROM doc.TableInstance AS ti
JOIN doc.Document      AS d ON d.Id = ti.DocumentId
JOIN doc.Project       AS p ON p.Id = d.ProjectId' + @stateJoin + N'{SHEET}' + @tiAp + CASE WHEN @rowApply <> N'' THEN @rowApply ELSE N'
JOIN doc.TableRow      AS r ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id AND r.IsDeleted = 0' END END;

        -- ⛔ RS (копії аркушів, людина 03.11): стан подання — СВОЄЇ копії (SheetCopyId екземпляра), номер у групі і назва
        -- «<Назва> N» (мова en, інакше код аркуша; з номером лише коли в групі є копії). Назва аркуша версії — літерал
        -- (опублікована версія незмінна); група шукається за аркушем ЦІЄЇ версії.
        SET @sheetNameLit = N'N''' + REPLACE(COALESCE((SELECT COALESCE(JSON_VALUE(CASE WHEN ISJSON(sdn.NameL10n) = 1 THEN sdn.NameL10n END, N'$.en'), sdn.Code)
                                                         FROM cfg.SheetDef AS sdn WHERE sdn.Id = @sheet), N''), N'''', N'''''') + N'''';
        SET @copyCols = CONCAT(N',
       CAST(COALESCE(dsh.CopyOrdinal, 1) AS smallint) AS _SheetCopyOrdinal,
       CONCAT(COALESCE(JSON_VALUE(gsn.NameOverride, N''$.en''), ', @sheetNameLit, N'),
              CASE WHEN ti.SheetCopyId IS NOT NULL OR COALESCE(gsn.HasCopies, 0) = 1
                   THEN CONCAT(N'' '', COALESCE(dsh.CopyOrdinal, 1)) ELSE N'''' END) AS _SheetDisplayName');
        -- ✎ b29 (rpt-sheetname-perf): група аркушів документа читається ОДНИМ наборовим з'єднанням (раніше — корельований
        -- агрегат по doc.DocumentSheet на кожен рядок вʼюхи: scan count = числу рядків). Без рядків групи - та сама назва аркуша.
        SET @sheetGroupJoin = CONCAT(N'
LEFT JOIN (SELECT g.DocumentId,
                  MAX(CASE WHEN g.CopyOfId IS NULL AND ISJSON(g.NameOverrideL10n) = 1 THEN g.NameOverrideL10n END) AS NameOverride,
                  MAX(CASE WHEN g.CopyOfId IS NOT NULL THEN 1 ELSE 0 END) AS HasCopies
             FROM doc.DocumentSheet AS g WHERE g.SheetDefId = ', CAST(@sheet AS nvarchar(10)), N' GROUP BY g.DocumentId) AS gsn ON gsn.DocumentId = d.Id');
        -- The sheet of an instance is read before its rows: a join hint in the joins below fixes the order of all joins of the view, and after
        -- the rows it was read once a row (pages of doc.DocumentSheet each time). Without a hint the order is free and the place is the old one.
        SET @sheetGroupJoin = N'
LEFT JOIN doc.DocumentSheet AS dsh ON dsh.Id = ti.SheetCopyId' + @sheetGroupJoin;
        IF CHARINDEX(N'{SHEET}', @fromSql) > 0
            SELECT @fromSql = REPLACE(@fromSql, N'{SHEET}', @sheetGroupJoin), @sheetGroupJoin = N'';
        -- ✎ B138 (B75, D-537): _WorkflowMode - режим погодження ЦІЄЇ версії (cfg.TemplateVersion.WorkflowMode: 0 SubmitApprove, 1 None),
        -- константа вʼюхи (опублікована версія незмінна), ОСТАННЬОЮ колонкою. _Status не змінюється (для None лишається 0).
        SET @copyCols = CONCAT(@copyCols, N',
       CAST(', CAST((SELECT wtv.WorkflowMode FROM cfg.SheetDef AS wsd JOIN cfg.TemplateVersion AS wtv ON wtv.Id = wsd.TemplateVersionId
                      WHERE wsd.Id = @sheet) AS nvarchar(3)), N' AS tinyint) AS _WorkflowMode');
        -- ✎ B138 / B146 (D-536, людина 16.11): _RecalculatedAfterSubmission - аркуш рядка поданий і після подання перерахований
        -- (rpt.fn_RecalculatedAfterSubmission, приєднана за станом a.Id); ОСТАННЬОЮ колонкою, після _WorkflowMode.
        SET @copyCols = CONCAT(@copyCols, N',
       ISNULL(ras.Marked, 0) AS _RecalculatedAfterSubmission');

        -- ✎ P5 (project-window §10.4, рішення П5/П10): _IsArchived - ОСТАННЬОЮ колонкою (адитивна): 0 - гаряча гілка, 1 - архівна.
        SET @copyCols = CONCAT(@copyCols, N',
       CAST({ISARC} AS bit) AS _IsArchived');
        -- F161: what the row is (rpt.fn_RowColumnsSql); after everything else.
        SET @rowCols = rpt.fn_RowColumnsSql(CAST(@id AS nvarchar(10)));
        -- F170: and the names, after everything else. A name is looked up by the value of the column as the view gives it.
        SET @links = (SELECT c.Code AS c, c.DataType AS k, SUBSTRING(t.Txt, LEN(@lead + N'.'), LEN(t.Txt) - LEN(@lead + N'.') + 1 - LEN(N' AS ' + QUOTENAME(c.Code))) AS e
                        FROM @cf AS c JOIN @acc AS a ON a.Seq = c.Seq CROSS APPLY (SELECT a.Sel AS Txt) AS t
                       WHERE c.DataType IN (5, 7) AND c.IsMonth = 0 ORDER BY c.Seq FOR JSON PATH);
        SELECT @nameCols = n.Sql, @namesOut = n.LeftOut, @nameJoins = n.Joins FROM rpt.fn_NameColumnsSql(CAST(@id AS nvarchar(10)), @view, 1006 - @limCols - @limText, (SELECT w.NameBytes FROM rpt.fn_ViewRowBytes(@vc) AS w), @links, CONCAT(@select, @selectText)) AS n;

        -- ✎ P5: текст гілки SELECT..WHERE (джерела - підстановками, rpt.fn_ViewBranchSources); вʼюха - гаряча UNION ALL архівна нижче.
        SET @body = CONCAT(N'SELECT p.Id AS _ProjectId, p.Code AS _ProjectCode,
       d.Id AS _DocumentId, d.BusinessKey AS _DocumentKey,
       ', @pkExpr, N' AS _PeriodKey,
       CAST(COALESCE(a.Status, 0) AS tinyint) AS _Status,
       r.Id AS _RowId, r.RowKey AS _RowKey, r.Ordinal AS _RowOrdinal', @select, @copyCols, @rowCols, @nameCols, N'
', @fromSql, N'
LEFT JOIN rpt.fn_RecalculatedAfterSubmission() AS ras ON ras.ApprovalStateId = a.Id', @lateJoin, @sheetGroupJoin, @joins, CASE WHEN @rowCols <> N'' THEN N'
LEFT JOIN cfg.RowDef AS rwd WITH (FORCESEEK (UQ_RowDef (TableDefId, RowKey))) ON rwd.TableDefId = ti.TableDefId AND rwd.RowKey = r.RowKey
OUTER APPLY rpt.fn_MonthUnder(rwd.ParentRowDefId) AS rup
LEFT JOIN rpt.fn_TotalRows() AS tot ON tot.RowDefId = rwd.Id' ELSE N'' END, @nameJoins, N'
WHERE ti.TableDefId = ', CAST(@id AS nvarchar(10)),
-- b14 (D-579, review L-7): a PerPeriodInstance table of a YearWithMonthColumns version is year-scoped (all values live in
-- the year anchor); the empty rows mirrored into a lazily created month instance (GET periodKey=202611) are not data.
-- fx-year-table-stale-copy-in-wide-view: the page shows such a table with the values of the first month, whatever month it is opened for
-- (MonthColumnRouter), so a later month is shown only where it has values of its own: a copy of the sheet, a project not kept by months.
-- (A table with month columns or with its months in rows is not here: @layout.)
             CASE WHEN @layout = 3 AND @rc = 1 THEN N'
  AND (ti.PeriodKey = (SELECT MIN(yp.PeriodKey) FROM doc.Period AS yp WHERE yp.ProjectId = d.ProjectId AND yp.PeriodKey / 100 = ti.PeriodKey / 100)
       OR (ti.SheetCopyId IS NOT NULL OR p.PeriodKind <> 0) AND EXISTS (SELECT 1 FROM doc.CellValue AS yc WHERE yc.PeriodKey = r.PeriodKey AND yc.TableRowId = r.Id AND yc.IsEmpty = 0))' ELSE N'' END,
-- R4: a version with a table per month and an approval: the first month without the rows added after its approval (rpt.fn_LateRow).
             CASE WHEN @rc = 0 AND EXISTS (SELECT 1 FROM cfg.SheetDef AS lsd JOIN cfg.TemplateVersion AS ltv ON ltv.Id = lsd.TemplateVersionId
                                            WHERE lsd.Id = @sheet AND ltv.WorkflowMode <> 1)
                  THEN N'
  AND NOT (ISNULL(a.ApprovedRowMark, 9223372036854775807) < r.Id AND EXISTS (SELECT 1 FROM rpt.fn_LateRow(0, r.Id, a.ApprovedRowMark, 0, 0, ti.SheetCopyId, d.ProjectId, ti.PeriodKey, ti.Id) AS late))' ELSE N'' END);

        -- ✎ F-9: гаряча гілка завжди у формі pc, архівна - той самий текст (з архівними джерелами нижче).
        SET @hotCnt = @n + @extra;
        SELECT @pcBody = @body, @arcCnt = @hotCnt, @arcOrv = @orvOn,
               @arcRv = CASE WHEN @rowApply <> N'' OR @rvApply <> N'' THEN 1 ELSE 0 END;
        -- ⛔ П5 (людина 15.12: «рік не переноситься через ліміт» - небажано): ліміт таблиць запиту - на ОБИДВІ гілки разом. Архівна
        -- гілка в формі pc, плюс її 9 службових таблиць (ti, d, p, r, a, ras x2, dsh, g), умова «немає в doc.*» і чинні джерела
        -- (arc.v_Calc*Eff - 4 таблиці замість однієї, 4 посилання): +12 на rv і на orv.
        SET @arcCnt = @arcCnt + 10 + 12 * CAST(@arcRv AS int) + 12 * CAST(@arcOrv AS int);
        IF @hotCnt + @arcCnt > 250
        BEGIN
            SET @failure = COALESCE(@failure, CONCAT(N'rpt.usp_GenerateTemplateViews: ', @header, N' (таблиця ', @id,
                                  N') з архівною гілкою має ', @hotCnt + @arcCnt, N' таблиць у запиті, вʼюха вміщує щонайбільше 250.'));
            INSERT INTO @bad (TemplateVersionId) VALUES (@tvId);
            GOTO next_table;
        END

        SET @sql = CONCAT(
N'CREATE OR ALTER VIEW rpt.', QUOTENAME(@view), N'
AS
', @marker, N': ', @header, N'. Не редагувати руками.', rpt.fn_NamesLeftOutLine(@namesOut), N'
', REPLACE(rpt.fn_ViewBranchSources(@body, 0), N'{ISARC}', N'0'), N'
  AND ISNULL(am.PeriodKey, 0) <> ti.PeriodKey
UNION ALL
', REPLACE(rpt.fn_ViewBranchSources(@pcBody, 1), N'{ISARC}', N'1'), N'
  AND am.PeriodKey = ti.PeriodKey;');

        -- ⚠ Порівнюється текст від позначки, а не весь: заголовок
        -- `CREATE OR ALTER VIEW` сервер не зобов'язаний зберігати дослівно.
        -- Вʼюха з тим самим ім'ям, зроблена руками (позначки немає), перезаписується.
        SET @existing = OBJECT_DEFINITION(OBJECT_ID(N'rpt.' + QUOTENAME(@view), N'V'));
        SET @pos = CHARINDEX(@marker, @existing);
        SET @ddl = CASE WHEN @existing IS NULL OR @pos = 0
                             OR SUBSTRING(@existing, @pos, LEN(@existing)) COLLATE Latin1_General_BIN2
                                <> SUBSTRING(@sql, CHARINDEX(@marker, @sql), LEN(@sql)) COLLATE Latin1_General_BIN2
                        THEN 1 ELSE 0 END;
        -- Q-17.slotmap: рядки rpt.ViewSlot цієї вʼюхи = бажана мапа (вʼюха без маршрутизації - жодного рядка). Різниця - переписати
        -- мапу й (за потреби) вʼюху в ОДНІЙ транзакції: читач не бачить вʼюху з чужою мапою (ALTER VIEW тримає Sch-M до коміту).
        SET @mapDiff = CASE WHEN EXISTS (SELECT ColumnDefId, Slot, Mo FROM @slot WHERE @useSlots = 1
                                         EXCEPT SELECT ColumnDefId, Slot, Mo FROM rpt.ViewSlot WHERE ViewName = @view)
                              OR EXISTS (SELECT ColumnDefId, Slot, Mo FROM rpt.ViewSlot WHERE ViewName = @view
                                         EXCEPT SELECT ColumnDefId, Slot, Mo FROM @slot WHERE @useSlots = 1)
                            THEN 1 ELSE 0 END;
        -- ✎ D-573: вʼюха «місяць - рядок» rpt.<вʼюха>_m поряд (rpt.usp_GenerateMonthView): місяці колонок версії. Широка без змін -
        -- спершу питання, чи _m потрібен DDL; інакше _m перебудовується в тій самій транзакції після широкої.
        SET @mCodes = (SELECT c.Code AS c, CASE WHEN c.IsMonthColumn = 1 AND c.MonthNumber BETWEEN 1 AND 12 THEN c.MonthNumber ELSE 0 END AS m,
                              CAST(CASE WHEN EXISTS (SELECT 1 FROM rpt.fn_YearTables() AS yt WHERE yt.TableDefId = @id AND yt.HasMonths = 1) THEN 1 ELSE 0 END AS tinyint) AS y,
                              CASE WHEN @rc = 0 THEN N'' END AS s
                         FROM cfg.ColumnDef AS c WHERE c.TableDefId = @id AND c.IsDeleted = 0 FOR JSON PATH);
        SET @mNeed = 0;
        IF @ddl = 0
        BEGIN
            EXEC rpt.usp_GenerateMonthView @View = @view, @Header = @header, @Marker = @marker, @Codes = @mCodes, @DdlWrap = @ddlWrap,
                 @Apply = 0, @Action = @mAction OUTPUT;
            SET @mNeed = CASE WHEN @mAction IN (N'Created', N'Altered') THEN 1 ELSE 0 END;
        END

        SET @ddlAttempt = 0;
        IF @ddl = 1 OR @mapDiff = 1 OR @mNeed = 1
        BEGIN
            -- M3: бюджет очікування виклику вичерпано - без спроби, одразу Blocked.
            SET @ddlAttempt = CASE WHEN @ddlSpent >= @ddlBudget THEN -1 ELSE 1 END;
            WHILE @ddlAttempt > 0
            BEGIN
                SET @ddlStart = SYSUTCDATETIME();
                BEGIN TRY
                    BEGIN TRANSACTION;
                    IF @mapDiff = 1
                    BEGIN
                        DELETE FROM rpt.ViewSlot WHERE ViewName = @view;
                        INSERT INTO rpt.ViewSlot (ViewName, ColumnDefId, Slot, Mo) SELECT @view, ColumnDefId, Slot, Mo FROM @slot WHERE @useSlots = 1;
                    END
                    IF @ddl = 1
                        EXEC sys.sp_executesql @ddlWrap, N'@d nvarchar(max)', @d = @sql;
                    EXEC rpt.usp_GenerateMonthView @View = @view, @Header = @header, @Marker = @marker, @Codes = @mCodes, @DdlWrap = @ddlWrap,
                         @Apply = 1, @Action = @mAction OUTPUT;   -- ✎ D-573
                    COMMIT TRANSACTION;
                    SET @ddlAttempt = 0;
                END TRY
                BEGIN CATCH
                    -- PSS-10: лише ВЛАСНА транзакція вʼюхи і лише очікування замка (1222) чи дедлок (1205) - повтор; інше - як і досі.
                    IF @entryTran = 0 AND XACT_STATE() <> 0
                        ROLLBACK TRANSACTION;
                    IF @entryTran > 0 OR ERROR_NUMBER() NOT IN (1222, 1205)
                        THROW;
                    SET @ddlSpent = @ddlSpent + DATEDIFF(MILLISECOND, @ddlStart, SYSUTCDATETIME());
                    IF @ddlAttempt >= @ddlTries OR @ddlSpent >= @ddlBudget
                        SET @ddlAttempt = -1;   -- спроби чи бюджет вичерпано
                    ELSE
                    BEGIN
                        SET @ddlAttempt = @ddlAttempt + 1;
                        WAITFOR DELAY '00:00:01';
                        SET @ddlSpent = @ddlSpent + 1000;
                    END
                END CATCH
            END
        END

        IF @ddlAttempt = -1
        BEGIN
            SET @blocked = @blocked + 1;
            SET @blockedWho = LEFT(COALESCE(@blockedWho + N', ', N'') + N'rpt.' + @view, 2000);
            INSERT INTO @result VALUES (@id, @view, N'Blocked', NULL);
            INSERT INTO @bad (TemplateVersionId) VALUES (@tvId);
        END
        ELSE IF @existing IS NULL
            INSERT INTO @result VALUES (@id, @view, N'Created', @namesOut);
        ELSE IF @ddl = 1 OR @mapDiff = 1
            INSERT INTO @result VALUES (@id, @view, N'Altered', @namesOut);
        ELSE
            INSERT INTO @result VALUES (@id, @view, N'Unchanged', @namesOut);

next_table:
        FETCH NEXT FROM cur_views INTO @id, @sheet, @header, @view, @tvId;
    END
    CLOSE cur_views;
    DEALLOCATE cur_views;

    -- perf-report-views-job-blocks-recalc: a version fingerprint only when ALL its tables of this call got a view (no 50422,
    -- Blocked or name clash); skipped versions already have theirs. A failed write does not break generation (the next run regenerates).
    BEGIN TRY
        -- The views were just written: their state after this call.
        DELETE FROM @vs;
        INSERT INTO @vs (TemplateVersionId, Sig)
        SELECT v.TemplateVersionId, rpt.fn_ViewsSig((SELECT tt.ViewName AS n FROM @tables AS tt WHERE tt.TemplateVersionId = v.TemplateVersionId FOR JSON PATH))
          FROM (SELECT DISTINCT TemplateVersionId FROM @tables) AS v;
        UPDATE s SET Fingerprint = f.Fingerprint, ViewsSig = v.Sig
          FROM rpt.ViewFingerprint AS s JOIN @vfp AS f ON s.Kind = 'V' AND s.Id = f.TemplateVersionId
          JOIN @vs AS v ON v.TemplateVersionId = f.TemplateVersionId
         WHERE EXISTS (SELECT 1 FROM @tables AS tt WHERE tt.TemplateVersionId = f.TemplateVersionId)
           AND NOT EXISTS (SELECT 1 FROM @bad AS b WHERE b.TemplateVersionId = f.TemplateVersionId);
        INSERT INTO rpt.ViewFingerprint (Kind, Id, Fingerprint, ViewsSig)
        SELECT 'V', f.TemplateVersionId, f.Fingerprint, v.Sig FROM @vfp AS f JOIN @vs AS v ON v.TemplateVersionId = f.TemplateVersionId
         WHERE EXISTS (SELECT 1 FROM @tables AS tt WHERE tt.TemplateVersionId = f.TemplateVersionId)
           AND NOT EXISTS (SELECT 1 FROM @bad AS b WHERE b.TemplateVersionId = f.TemplateVersionId)
           AND NOT EXISTS (SELECT 1 FROM rpt.ViewFingerprint AS s WHERE s.Kind = 'V' AND s.Id = f.TemplateVersionId);
        -- Full generation: remove rows of versions that are no longer published/obsolete.
        IF @TemplateVersionId IS NULL
            DELETE FROM rpt.ViewFingerprint
             WHERE Kind = 'V' AND NOT EXISTS (SELECT 1 FROM cfg.TemplateVersion AS tv WHERE tv.Id = rpt.ViewFingerprint.Id AND tv.Status IN (1, 2));
    END TRY
    BEGIN CATCH
        IF XACT_STATE() = -1
            THROW;
    END CATCH

    -- One table that fails does not take away what the views of the others left out: the rows first, the error behind them (F238).
    IF @clash IS NOT NULL OR @failure IS NOT NULL OR @blocked > 0
        SELECT TableDefId, N'rpt.' + ViewName AS ViewName, Action, Warning FROM @result ORDER BY TableDefId;

    IF @clash IS NOT NULL
    BEGIN
        SET @message = CONCAT(
            N'rpt.usp_GenerateTemplateViews: дві таблиці дають одне ім''я вʼюхи rpt.', @clash,
            N' (', @clashWho, N'). Змініть код шаблону, аркуша чи таблиці так, щоб вони відрізнялися не лише розділовими знаками чи регістром.');
        THROW 50409, @message, 1;
    END

    -- Q-17.slotmap: рядки мапи вʼюх, яких у базі вже немає, - прибрати (лише при повній генерації; рядки іншої процедури
    -- належать наявним вʼюхам і лишаються).
    IF @TemplateVersionId IS NULL
        DELETE FROM rpt.ViewSlot WHERE OBJECT_ID(N'rpt.' + QUOTENAME(ViewName), N'V') IS NULL;

    IF @failure IS NOT NULL
        THROW 50422, @failure, 1;

    -- PSS-10: вʼюхи, DDL яких не дочекався Sch-M за читачами, лишилися старими - повторюваний збій; відбиток не пишеться.
    IF @blocked > 0
    BEGIN
        SET @message = LEFT(CONCAT(N'rpt.usp_GenerateTemplateViews: ', @blocked, N' view(s) kept the previous definition, readers held them longer than ',
                                   @ddlWait, N' ms x ', @ddlTries, N' attempt(s) (call budget ', @ddlBudget, N' ms, waited ', @ddlSpent,
                                   N' ms): ', @blockedWho, N'. Run it again.'), 2048);
        THROW 50424, @message, 1;
    END

    -- AN-155d: відбиток пишемо лише після успішної ПОВНОЇ генерації; збій запису не ламає генерацію (наступний старт перегенерує).
    IF @TemplateVersionId IS NULL
    BEGIN TRY
        IF EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 3 AND major_id = SCHEMA_ID(N'rpt') AND minor_id = 0 AND name = @fpName)
            SET @fpSql = N'sys.sp_updateextendedproperty';
        ELSE
            SET @fpSql = N'sys.sp_addextendedproperty';
        -- The property belongs to the schema: writing it waits for everyone who is just building a plan for a view of rpt, and all who come after
        -- wait behind it. One second, no more; without it the next run asks each template apart and finds nothing to do.
        SET @fpSql = N'SET LOCK_TIMEOUT 1000; EXEC ' + @fpSql + N' @name = @n, @value = @v, @level0type = N''SCHEMA'', @level0name = N''rpt'';';
        EXEC sys.sp_executesql @fpSql, N'@n sysname, @v varchar(64)', @n = @fpName, @v = @fp;
    END TRY
    BEGIN CATCH
        -- нічого: без відбитка наступний старт просто згенерує все.
        SET @fp = @fp;
    END CATCH

    SELECT TableDefId, N'rpt.' + ViewName AS ViewName, Action, Warning FROM @result ORDER BY TableDefId;
END;
GO

-- ══ RPT-STABLE (Part A): version-less report views ═══════════════════════════
-- One view per (Template, Sheet, Table) across ALL Published/Deprecated versions: rpt.v_<Tpl>_<Sheet>_<Table> (no version
-- suffix, same sanitising / 128-char hash rule as the _vN views). The _vN views and rpt.usp_GenerateTemplateViews are NOT
-- touched (D-53 contract kept, golden guard stays byte-identical); this is a separate procedure called by the application
-- right after it (ReportViewGenerator), or by a DBA:  EXEC rpt.usp_GenerateStableViews [@TemplateVersionId], [@MonthRouting = 1].
--   * rows       : WHERE ti.TableDefId IN (that table in every published version);
--   * columns    : UNION by ColumnDef.Code over those versions, ordered by first appearance (version creation order, Id),
--                  NEVER removed (a column dropped in v3 stays, NULL for rows of v3);
--   * read       : ONE pass - a single OUTER APPLY pc over doc.CellValue with MAX(CASE WHEN ColumnDefId IN (<ids of the code>) ..)
--                  instead of a LEFT JOIN per column; month-routed (Q-17) columns use the same sv/sc/fam owner scheme as _vN;
--   * _TemplateVersion : service column, nvarchar, taken PER ROW from the version of the row's own TableDef (a constant CASE
--                  over ti.TableDefId, no extra join), never from Project.TemplateVersionId - one project may show some periods
--                  as v1 and later periods as v2;
--   * _WorkflowMode : B138 (B75, D-537) - service column, tinyint, LAST in the list: cfg.TemplateVersion.WorkflowMode (0 SubmitApprove,
--                  1 None) of the version of the row's own TableDef (a constant CASE over ti.TableDefId, like _TemplateVersion),
--                  never of the version passed to the procedure; _Status is not changed (stays 0 for a None version);
--   * _RecalculatedAfterSubmission : B138 / B146 (D-536) - service column, tinyint, LAST (after _WorkflowMode): 1 when the row's sheet state
--                  is Submitted and was recalculated after the submission (rpt.fn_RecalculatedAfterSubmission joined on the
--                  state key a.Id - evaluated per sheet state, not per row), else 0;
--   * type conflict : a code whose storage family differs between versions (e.g. string in v1, number in v2) becomes nvarchar
--                  (every value converted to text); the proc returns a Warning for it; such a column is not month-routed and
--                  not overlaid with methodology results;
--   * limits     : more than 1000 columns (SQL Server view limit 1024) -> 50422 for that table, the others are generated;
--   * names      : a stable name equal to another stable name or to any _vN name is NOT generated (50409 at the end);
--   * archive    : R-1 (D-498) - UNION ALL over arc.* for the months in the archive (_IsArchived = 1, last column);
--                  the hot copy wins. ✎ P5: the archive branch reads calculated values from arc.v_Calc*Eff (the snapshot
--                  of the period), the _vN views have an archive branch too (rpt.usp_GenerateTemplateViews).
-- Idempotent: the text is a pure function of the structure; an equal existing view is left alone (Unchanged).
-- Result set: ViewName, Action (Created / Altered / Unchanged), Warning (nullable).
-- AN-155d: @OnlyIfChanged = 1 — як у rpt.usp_GenerateTemplateViews (власна розширена властивість `ecr.stableviews.fingerprint`);
-- пропуск повертає один рядок (N'', N'Skipped', JSON of the views without room for names or NULL).
-- ⛔ B126 (D-525): записувачі стабільних вʼюх ШАБЛОНУ серіалізуються. Раніше прогін «усі шаблони» (старт застосунку) знімав
-- перелік опублікованих версій на початку, а вʼюху шаблону писав через секунди-хвилини, у циклі по всіх шаблонах; паралельна
-- генерація шаблону після публікації писала свіжий стан РАНІШЕ, і застарілий знімок перетирав її (вʼюха без нової версії до
-- наступної перегенерації). Тепер:
--   * з @TemplateVersionId - транзакційний sp_getapplock `ecr.rpt.stableviews.template.<TemplateId>` (Exclusive) ДО читання
--     @gt: стан шаблону читається ПІД замком, і останній записувач пише свіжий стан. Замок транзакційний (а не сеансовий):
--     з XACT_ABORT ON таймаут команди клієнта / помилка відкочують транзакцію й звільняють замок - сеансовий лишився б на
--     зʼєднанні в пулі до його скидання. Ціна: DDL вʼюх шаблону комітиться разом (читач бачить узгоджений набір);
--   * без версії - знімок лише для пропуску (AN-155d) і переліку шаблонів; кожен шаблон генерується вкладеним викликом
--     з версією (той самий замок, свіжий стан). Шаблон, замок якого не взято за @LockTimeoutMs (типово 15 с), пропускається
--     з рядком Action = N'Busy' і попередженням: той, хто тримає замок, сам пише свіжий стан; відбиток тоді не зберігається
--     (наступний старт повторить) - прогін не висить на чужому замку до стелі 1800 с;
--   * з версією замок чекає @LockTimeoutMs, далі 50423 (повторюваний збій). Очікування і генерація ділять ОДНУ стелю команди
--     клієнта: ReportViewGenerator передає половину своєї стелі (60 с -> 30 с, 300 с -> 150 с), друга половина - генерації;
--     типове значення 30 с - та сама половина типової стелі 60 с (DBA через sqlcmd без стелі теж не чекає безкінечно).
-- ⛔ F41 (D-615, replaces two points above): TABLE BY TABLE. The wide view, its _b, _m, _mm and its map of places change in one short transaction
--   of their own, right after their texts are built, so a reader waits for one table and not for the template (up to 201 s before).
--   * The lock of the template belongs to the TRANSACTION and is taken again for each table: a call cut off by anybody (time limit, cancel, lost
--     connection, a tool with a pool) is rolled back by the server and holds nobody up. Between two tables another run may come in. It has read
--     the state of the template later, so it goes on and this one stops: row 'W' in rpt.ViewFingerprint names the run that writes; who finds
--     another name there, or none, ends with 50423 and changes nothing more (B126: an old state is never written over a new one). In a
--     transaction of the caller the lock and all changes belong to that transaction, as before.
--   * A table whose readers do not let go keeps its old views, the others are new: 50424 names it, and the row 'T' in rpt.ViewFingerprint lets
--     the next run (@OnlyIfChanged = 1) go on with the rest. The rows go when the whole template is done.
--   * The map project -> scope is written after the last table. If a scope still in use goes away, the new views do not know it:
--     then, and only then, all tables and the map change in one transaction.
-- @Nested / @ResultJson / @ErrorNumber / @ErrorMessage - лише для вкладеного виклику з цієї ж процедури.
-- ✎ PSS-10 (аудит 20.11): CREATE OR ALTER VIEW чекає Sch-M не довше @DdlLockTimeoutMs (типово 5000 мс): інакше він стояв би в
-- черзі за довгим читачем (SSRS), а за ним - усі нові читачі вʼюхи. Не дочекався (1222) чи дедлок (1205) - відкат транзакції
-- шаблону (набір лишається узгодженим, B126), 50424 (повторюваний збій; застосунок відкладає задачу), у прогоні «усі шаблони» -
-- рядок Action = N'Blocked' з причиною і без відбитка. Повтор усередині процедури не робиться: він перегенерував би весь шаблон.
CREATE OR ALTER PROCEDURE rpt.usp_GenerateStableViews
    @TemplateVersionId int = NULL,
    @MonthRouting bit = 0,
    @OnlyIfChanged bit = 0,
    @LockTimeoutMs int = NULL,
    @Nested bit = 0,
    @ResultJson nvarchar(max) = NULL OUTPUT,
    @ErrorNumber int = NULL OUTPUT,
    @ErrorMessage nvarchar(2048) = NULL OUTPUT,
    @DdlLockTimeoutMs int = NULL
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;
    -- perf-report-views-job-blocks-recalc: background generation yields to interactive work - it is the deadlock victim (1205 - PSS-10 retry).
    SET DEADLOCK_PRIORITY LOW;

    -- PSS-10: межа очікування Sch-M на DDL однієї вʼюхи.
    DECLARE @ddlWait int = COALESCE(@DdlLockTimeoutMs, 5000);
    IF @ddlWait < 1
        THROW 50017, N'rpt.usp_GenerateStableViews: @DdlLockTimeoutMs має бути додатним.', 1;
    DECLARE @ddlWrap nvarchar(200) = N'SET LOCK_TIMEOUT ' + CAST(@ddlWait AS nvarchar(10)) + N'; EXEC sys.sp_executesql @d;';

    DECLARE @fp varchar(64) = rpt.fn_ViewsFingerprint(@MonthRouting);
    DECLARE @fpName sysname = N'ecr.stableviews.fingerprint';
    DECLARE @fpSql nvarchar(400);

    DECLARE @result TABLE (ViewName sysname NOT NULL, Action nvarchar(16) NOT NULL, Warning nvarchar(2000) NULL);

    -- B126: шаблон запиту і його замок - ДО читання @gt (стан шаблону читається під замком).
    DECLARE @tid int, @lockRc int, @lockRes nvarchar(255), @lockWait int, @entryTran int = @@TRANCOUNT, @lockMsg nvarchar(2048);
    IF @TemplateVersionId IS NOT NULL
    BEGIN
        SELECT @tid = TemplateId FROM cfg.TemplateVersion WHERE Id = @TemplateVersionId;
        IF @tid IS NULL
        BEGIN
            -- Невідома версія: нічого не генерується (раніше - мовчки ВСІ шаблони, без замка).
            IF @Nested = 1
                SET @ResultJson = N'[]';
            ELSE
                SELECT ViewName, Action, Warning FROM @result;
            RETURN;
        END

        SET @lockWait = COALESCE(@LockTimeoutMs, 30000);
        SET @lockRes = CONCAT(N'ecr.rpt.stableviews.template.', @tid);
        BEGIN TRANSACTION;
        EXEC @lockRc = sys.sp_getapplock @Resource = @lockRes, @LockMode = N'Exclusive', @LockOwner = N'Transaction',
                                         @LockTimeout = @lockWait;
        IF @lockRc < 0
        BEGIN
            IF @entryTran = 0
                ROLLBACK TRANSACTION;
            ELSE
                COMMIT TRANSACTION;   -- лише знімає вкладеність; транзакцію викликача не чіпаємо
            SET @lockMsg = CONCAT(N'rpt.usp_GenerateStableViews: the stable views of template ', @tid,
                                  N' are being regenerated by another session (lock ', @lockRes, N' not granted within ', @lockWait,
                                  N' ms, code ', @lockRc, N'); run it again.');
            IF @Nested = 1
            BEGIN
                SELECT @ErrorNumber = 50423, @ErrorMessage = @lockMsg, @ResultJson = N'[]';
                RETURN;
            END;
            THROW 50423, @lockMsg, 1;
        END
    END

    -- perf-report-views-job-blocks-recalc (AC-2): input fingerprint of the TEMPLATE's stable views (rpt.fn_ViewsFingerprintOf, Kind 'S') - under
    -- the template lock, before its state is read; written at the end if all template views were generated. The "all templates, only
    -- changed" run skips a template whose fingerprint did not change and whose views exist.
    DECLARE @tfp varchar(64) = CASE WHEN @tid IS NOT NULL
                                    THEN (SELECT f.Fingerprint FROM rpt.fn_ViewsFingerprintOf(@MonthRouting) AS f WHERE f.Kind = 'S' AND f.Id = @tid) END;

    -- Every table of every published version.
    DECLARE @gt TABLE (
        TableDefId int NOT NULL PRIMARY KEY, SheetDefId int NOT NULL, TemplateVersionId int NOT NULL, TemplateId int NOT NULL,
        TemplateCode nvarchar(64) NOT NULL, SheetCode nvarchar(64) NOT NULL, TableCode nvarchar(64) NOT NULL,
        VersionText nvarchar(20) NOT NULL, LayoutKind tinyint NOT NULL, HasMonths bit NOT NULL, GroupId int NULL, Routed bit NOT NULL, Rc bit NOT NULL);
    -- D-474: Routed - маршрутизація місяців ВЕРСІЇ таблиці: прапор (усі версії) або розкладка версії YearWithMonthColumns (1).
    -- ✎ L5 (D-544): Rc - маршрутизація ОБЧИСЛЮВАНИХ колонок (Formula/Calculated) версії: лише Layout = 1, прапор її не дає.
    INSERT INTO @gt (TableDefId, SheetDefId, TemplateVersionId, TemplateId, TemplateCode, SheetCode, TableCode, VersionText, LayoutKind, HasMonths, Routed, Rc)
    SELECT td.Id, sd.Id, tv.Id, t.Id, t.Code, sd.Code, td.Code, tv.[Version],
           COALESCE(yt.ReadAs, td.LayoutKind), COALESCE(yt.HasMonths, 0),   -- as in the _vN procedure
           CASE WHEN @MonthRouting = 1 OR tv.Layout = 1 THEN 1 ELSE 0 END,
           CASE WHEN tv.Layout = 1 THEN 1 ELSE 0 END
      FROM cfg.TableDef AS td
      JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
      JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId
      JOIN cfg.Template AS t ON t.Id = tv.TemplateId
      LEFT JOIN rpt.fn_YearTables() AS yt ON yt.TableDefId = td.Id
     WHERE tv.Status IN (1, 2) AND td.IsDeleted = 0 AND sd.IsDeleted = 0;

    DECLARE @groups TABLE (
        GroupId int IDENTITY(1, 1) PRIMARY KEY, TemplateId int NOT NULL, TemplateCode nvarchar(64) NOT NULL,
        SheetCode nvarchar(64) NOT NULL, TableCode nvarchar(64) NOT NULL, Header nvarchar(400) NOT NULL, ViewName nvarchar(400) NOT NULL);
    INSERT INTO @groups (TemplateId, TemplateCode, SheetCode, TableCode, Header, ViewName)
    SELECT g.TemplateId, g.TemplateCode, g.SheetCode, g.TableCode,
           -- PT-2 (D-535): заголовок іде в коментар «--» тіла вʼюхи (EXECUTE AS OWNER) - перенос рядка в коді вивів би решту з коментаря.
           REPLACE(REPLACE(CONCAT(N'template ', g.TemplateCode, N', sheet ', g.SheetCode, N', table ', g.TableCode, N', all versions'), NCHAR(13), N' '), NCHAR(10), N' '),
           CONCAT(N'v_', g.TemplateCode, N'_', g.SheetCode, N'_', g.TableCode)
      FROM (SELECT DISTINCT TemplateId, TemplateCode, SheetCode, TableCode FROM @gt) AS g;
    UPDATE x SET GroupId = g.GroupId
      FROM @gt AS x
      JOIN @groups AS g ON g.TemplateId = x.TemplateId AND g.SheetCode = x.SheetCode AND g.TableCode = x.TableCode;

    -- Names: stable ('S') and per-version ('V') names go through the same sanitising / hashing rule as the _vN views.
    DECLARE @nm TABLE (Kind char(1) NOT NULL, Ref int NOT NULL, Name nvarchar(400) NOT NULL, PRIMARY KEY (Kind, Ref));
    INSERT INTO @nm (Kind, Ref, Name)
    SELECT 'S', GroupId, ViewName FROM @groups
    UNION ALL
    SELECT 'V', TableDefId, CONCAT(N'v_', TemplateCode, N'_', SheetCode, N'_', TableCode, N'_v', VersionText) FROM @gt;

    -- B126: з версією (і в кожному вкладеному виклику прогону «усі шаблони») імена ЧУЖИХ шаблонів потрібні лише для збігу з
    -- іменами цього шаблону. Очищення імені зберігає довжину (≤ 128; довше - хеш рівно 128 символів), тож чуже ім'я іншої
    -- ефективної довжини збігтися не може - його не очищаємо (інакше прогін по N шаблонах очищав би всі імена бази N разів).
    IF @tid IS NOT NULL
    BEGIN
        DECLARE @own TABLE (Kind char(1) NOT NULL, Ref int NOT NULL, PRIMARY KEY (Kind, Ref));
        INSERT INTO @own (Kind, Ref)
        SELECT 'S', GroupId FROM @groups WHERE TemplateId = @tid
        UNION ALL
        SELECT 'V', TableDefId FROM @gt WHERE TemplateId = @tid;
        -- The lengths first, 128 at most: compared name by name, every name of the base met every name of this template.
        DECLARE @lengths TABLE (Chars int NOT NULL PRIMARY KEY);
        INSERT INTO @lengths (Chars)
        SELECT DISTINCT CASE WHEN DATALENGTH(m.Name) / 2 > 128 THEN 128 ELSE DATALENGTH(m.Name) / 2 END
          FROM @nm AS m JOIN @own AS o ON o.Kind = m.Kind AND o.Ref = m.Ref;
        DELETE n FROM @nm AS n
         WHERE NOT EXISTS (SELECT 1 FROM @own AS o WHERE o.Kind = n.Kind AND o.Ref = n.Ref)
           AND NOT EXISTS (SELECT 1 FROM @lengths AS l WHERE l.Chars = CASE WHEN DATALENGTH(n.Name) / 2 > 128 THEN 128 ELSE DATALENGTH(n.Name) / 2 END);
    END

    DECLARE @k char(1), @ref int, @raw nvarchar(400), @pos int;
    DECLARE cur_names CURSOR LOCAL FAST_FORWARD FOR SELECT Kind, Ref FROM @nm;
    OPEN cur_names;
    FETCH NEXT FROM cur_names INTO @k, @ref;
    WHILE @@FETCH_STATUS = 0
    BEGIN
        SELECT @raw = Name FROM @nm WHERE Kind = @k AND Ref = @ref;
        SET @pos = PATINDEX(N'%[^A-Za-z0-9_]%', @raw COLLATE Latin1_General_BIN2);
        WHILE @pos > 0
        BEGIN
            SET @raw = STUFF(@raw, @pos, 1, N'_');
            SET @pos = PATINDEX(N'%[^A-Za-z0-9_]%', @raw COLLATE Latin1_General_BIN2);
        END
        IF LEN(@raw) > 128
            SET @raw = LEFT(@raw, 115) + N'_' + LEFT(CONVERT(varchar(64), HASHBYTES('SHA2_256', @raw), 2), 12);
        UPDATE @nm SET Name = @raw WHERE Kind = @k AND Ref = @ref;
        FETCH NEXT FROM cur_names INTO @k, @ref;
    END
    CLOSE cur_names;
    DEALLOCATE cur_names;

    UPDATE g SET ViewName = n.Name FROM @groups AS g JOIN @nm AS n ON n.Kind = 'S' AND n.Ref = g.GroupId;

    -- A stable name that equals another stable name or any _vN name is not generated (collation of the database, as the server compares names).
    -- As in the _vN proc, only the template of the requested version matters: a clash elsewhere does not block this call.
    DELETE FROM @groups WHERE @tid IS NOT NULL AND TemplateId <> @tid;
    DECLARE @clashNames TABLE (Name nvarchar(400) NOT NULL);
    INSERT INTO @clashNames
    SELECT n.Name FROM @nm AS n GROUP BY n.Name
     HAVING COUNT(*) > 1 AND MAX(CASE n.Kind WHEN 'S' THEN 1 ELSE 0 END) = 1
        AND n.Name IN (SELECT g.ViewName FROM @groups AS g);
    DECLARE @clash nvarchar(400) = (SELECT TOP (1) Name FROM @clashNames ORDER BY Name);
    DECLARE @clashWho nvarchar(1500) = STUFF((
        SELECT N'; ' + g.Header FROM @groups AS g WHERE g.ViewName = @clash ORDER BY g.GroupId
        FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 2, N'');
    DELETE FROM @groups WHERE ViewName IN (SELECT Name FROM @clashNames);

    -- ⛔ B129 (D-534, людина 15.11 - варіант «За проєктом»): пара перейменування (cfg.ColumnRename) діє для РЯДКА вʼюхи, лише якщо
    -- прив'язана до проєкту рядка (cfg.ColumnRenameProject, B127) або застаріла глобальна (IsLegacyGlobal = 1). Скоуп - проєкти
    -- з однаковим набором прив'язаних пар шаблону: 0 - лише глобальні (усі інші проєкти, і нові), 1..k - за набором. Читачі
    -- набору Id «коду з аліасами» (pc, мапа слотів rpt.ViewSlot зі Scope, rv, fam/sc) і рядки таблиць R-2 беруть Id/таблиці
    -- скоупу 0 безумовно, а надлишок скоупу s - лише для проєкту рядка зі скоупу s. Без проєктних пар текст вʼюхи - як до B129.
    DECLARE @rp TABLE (FromId int NOT NULL, ToId int NOT NULL, IsLegacy bit NOT NULL, PRIMARY KEY (FromId, ToId));
    DECLARE @pb TABLE (ProjectId int NOT NULL, FromId int NOT NULL, ToId int NOT NULL, PRIMARY KEY (ProjectId, FromId, ToId));
    DECLARE @ps TABLE (ProjectId int NOT NULL PRIMARY KEY, Scope int NOT NULL);
    DECLARE @scopes TABLE (Scope int NOT NULL PRIMARY KEY, Projects nvarchar(max) NULL);
    DECLARE @sp TABLE (Scope int NOT NULL, FromId int NOT NULL, ToId int NOT NULL, PRIMARY KEY (Scope, FromId, ToId));
    INSERT INTO @rp (FromId, ToId, IsLegacy)
    SELECT rr.FromColumnDefId, rr.ToColumnDefId, rr.IsLegacyGlobal
      FROM cfg.ColumnRename AS rr
      JOIN cfg.ColumnDef AS ca ON ca.Id = rr.FromColumnDefId
      JOIN cfg.ColumnDef AS cb ON cb.Id = rr.ToColumnDefId
      JOIN @gt AS ga ON ga.TableDefId = ca.TableDefId
      JOIN @gt AS gb ON gb.TableDefId = cb.TableDefId
     WHERE ga.TemplateId = gb.TemplateId AND (@tid IS NULL OR ga.TemplateId = @tid);
    INSERT INTO @pb (ProjectId, FromId, ToId)
    SELECT DISTINCT b.ProjectId, b.FromColumnDefId, b.ToColumnDefId
      FROM cfg.ColumnRenameProject AS b JOIN @rp AS p ON p.FromId = b.FromColumnDefId AND p.ToId = b.ToColumnDefId
      JOIN doc.Project AS pr ON pr.Id = b.ProjectId   -- B129 F13: видалений проєкт скоупу не має (його рядок rpt.ViewProjectScope прибирається)
     WHERE p.IsLegacy = 0;
    DECLARE @psig TABLE (ProjectId int NOT NULL PRIMARY KEY, Sig varbinary(32) NOT NULL);
    INSERT INTO @psig (ProjectId, Sig)
    SELECT x.ProjectId,
           CAST(HASHBYTES('SHA2_256', (SELECT N',' + CAST(b.FromId AS nvarchar(10)) + N'>' + CAST(b.ToId AS nvarchar(10))
                                         FROM @pb AS b WHERE b.ProjectId = x.ProjectId ORDER BY b.FromId, b.ToId
                                          FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)')) AS varbinary(32))
      FROM (SELECT DISTINCT ProjectId FROM @pb) AS x;   -- FOR XML PATH, а не агрегат рядків 2017+ (D-101)
    -- @tid IS NULL - лише прогін «усі шаблони» (@TemplateVersionId IS NULL; невідома версія вийшла вище): він нічого не генерує
    -- (пропуск AN-155d або вкладені виклики з версією нижче), тож @ps і rpt.ViewProjectScope тут не потрібні й не пишуться.
    -- ⛔ Конкурентність: @tid NOT NULL лише після sys.sp_getapplock шаблону вище (B126, транзакційний, Exclusive) - виділення
    -- MAX(Scope) + ROW_NUMBER нижче завжди під замком шаблону, у тій самій транзакції, що й вʼюхи та rpt.ViewProjectScope.
    IF @tid IS NOT NULL
    BEGIN
        -- D1 (оновлення наявної бази): перший прогін шаблону без рядків rpt.ViewScopeSig ЗБЕРІГАЄ номери rpt.ViewProjectScope
        -- (тексти пропущених вʼюх зібрані під ними). Номер s отримує поточний підпис своїх проєктів, якщо він у них один і не
        -- зайнятий меншим номером; решта номерів до найбільшого відомого (rpt.ViewProjectScope і мапа слотів rpt.ViewSlot вʼюх
        -- шаблону) резервуються заглушкою (4 байти - не збігається з 32-байтовим SHA2): новий набір пар їх не отримає.
        IF NOT EXISTS (SELECT 1 FROM rpt.ViewScopeSig WHERE TemplateId = @tid)
        BEGIN
            DECLARE @seedMax int = (SELECT MAX(u.Scope)
                                      FROM (SELECT v.Scope FROM rpt.ViewProjectScope AS v WHERE v.TemplateId = @tid
                                            UNION ALL
                                            SELECT vs.Scope FROM rpt.ViewSlot AS vs JOIN @groups AS g ON g.ViewName = vs.ViewName) AS u);
            IF @seedMax > 0
            BEGIN
                INSERT INTO rpt.ViewScopeSig (TemplateId, Sig, Scope)
                SELECT @tid, d.Sig, d.Scope
                  FROM (SELECT o.Scope, MIN(o.Sig) AS Sig, ROW_NUMBER() OVER (PARTITION BY MIN(o.Sig) ORDER BY o.Scope) AS Rn
                          FROM (SELECT v.Scope, p.Sig FROM rpt.ViewProjectScope AS v JOIN @psig AS p ON p.ProjectId = v.ProjectId
                                 WHERE v.TemplateId = @tid AND v.Scope > 0) AS o
                         GROUP BY o.Scope
                        HAVING MIN(o.Sig) = MAX(o.Sig)) AS d
                 WHERE d.Rn = 1;
                DECLARE @seedN int = 1;
                WHILE @seedN <= @seedMax
                BEGIN
                    IF NOT EXISTS (SELECT 1 FROM rpt.ViewScopeSig WHERE TemplateId = @tid AND Scope = @seedN)
                        INSERT INTO rpt.ViewScopeSig (TemplateId, Sig, Scope) VALUES (@tid, CAST(@seedN AS varbinary(4)), @seedN);
                    SET @seedN += 1;
                END
            END
        END
        -- D1: новий підпис - наступний номер шаблону (порядок - за найменшим проєктом підпису); наявні номери не змінюються.
        INSERT INTO rpt.ViewScopeSig (TemplateId, Sig, Scope)
        SELECT @tid, n.Sig,
               COALESCE((SELECT MAX(v.Scope) FROM rpt.ViewScopeSig AS v WHERE v.TemplateId = @tid), 0)
               + ROW_NUMBER() OVER (ORDER BY n.FirstProject)
          FROM (SELECT Sig, MIN(ProjectId) AS FirstProject FROM @psig GROUP BY Sig) AS n
         WHERE NOT EXISTS (SELECT 1 FROM rpt.ViewScopeSig AS v WHERE v.TemplateId = @tid AND v.Sig = n.Sig);
        INSERT INTO @ps (ProjectId, Scope)
        SELECT p.ProjectId, v.Scope FROM @psig AS p JOIN rpt.ViewScopeSig AS v ON v.TemplateId = @tid AND v.Sig = p.Sig;
    END
    INSERT INTO @scopes (Scope, Projects)
    SELECT 0, NULL
    UNION ALL
    SELECT DISTINCT ps.Scope, NULL FROM @ps AS ps;
    -- Z2: the map project -> scope is written after the last table (the new views know the old scopes too); @whole - one of them goes away.
    DECLARE @scopeDiff bit = 0, @whole bit = 0;
    IF @tid IS NOT NULL
    BEGIN
        IF EXISTS (SELECT v.ProjectId, v.Scope FROM rpt.ViewProjectScope AS v WHERE v.TemplateId = @tid EXCEPT SELECT p.ProjectId, p.Scope FROM @ps AS p)
           OR EXISTS (SELECT p.ProjectId, p.Scope FROM @ps AS p EXCEPT SELECT v.ProjectId, v.Scope FROM rpt.ViewProjectScope AS v WHERE v.TemplateId = @tid)
            SET @scopeDiff = 1;
        IF EXISTS (SELECT 1 FROM rpt.ViewProjectScope AS v JOIN doc.Project AS pr ON pr.Id = v.ProjectId
                    WHERE v.TemplateId = @tid AND v.Scope > 0 AND NOT EXISTS (SELECT 1 FROM @scopes AS sc WHERE sc.Scope = v.Scope))
            SET @whole = 1;
    END
    INSERT INTO @sp (Scope, FromId, ToId)
    SELECT sc.Scope, p.FromId, p.ToId FROM @scopes AS sc CROSS JOIN @rp AS p WHERE p.IsLegacy = 1
    UNION
    SELECT ps.Scope, b.FromId, b.ToId FROM @pb AS b JOIN @ps AS ps ON ps.ProjectId = b.ProjectId;

    -- R-2: groups of one template linked by the rename map (a table renamed by a version migration): transitive closure, PER SCOPE
    -- (B129). Every name of the class reads the tables of the whole class, like the column aliases below do for columns.
    DECLARE @glink TABLE (Scope int NOT NULL, GroupId int NOT NULL, Other int NOT NULL, PRIMARY KEY (Scope, GroupId, Other));
    INSERT INTO @glink (Scope, GroupId, Other)
    SELECT DISTINCT sp.Scope, ga.GroupId, gb.GroupId
      FROM @sp AS sp
      JOIN cfg.ColumnDef AS ca ON ca.Id = sp.FromId
      JOIN cfg.ColumnDef AS cb ON cb.Id = sp.ToId
      JOIN @gt AS ga ON ga.TableDefId = ca.TableDefId
      JOIN @gt AS gb ON gb.TableDefId = cb.TableDefId
     WHERE ga.GroupId <> gb.GroupId AND ga.TemplateId = gb.TemplateId;
    INSERT INTO @glink (Scope, GroupId, Other)
    SELECT l.Scope, l.Other, l.GroupId FROM @glink AS l
     WHERE NOT EXISTS (SELECT 1 FROM @glink AS z WHERE z.Scope = l.Scope AND z.GroupId = l.Other AND z.Other = l.GroupId);
    WHILE 1 = 1
    BEGIN
        INSERT INTO @glink (Scope, GroupId, Other)
        SELECT DISTINCT x.Scope, x.GroupId, y.Other FROM @glink AS x JOIN @glink AS y ON y.Scope = x.Scope AND y.GroupId = x.Other
         WHERE x.GroupId <> y.Other
           AND NOT EXISTS (SELECT 1 FROM @glink AS z WHERE z.Scope = x.Scope AND z.GroupId = x.GroupId AND z.Other = y.Other);
        IF @@ROWCOUNT = 0 BREAK;
    END
    -- R-2: the tables of the current group AND of the groups linked to it (union of the scopes; @gxs - per scope).
    DECLARE @gx TABLE (TableDefId int NOT NULL PRIMARY KEY);
    DECLARE @gxs TABLE (Scope int NOT NULL, TableDefId int NOT NULL, PRIMARY KEY (Scope, TableDefId));

    -- One template and nothing changed since its views were made: no work. Asked under the lock of the template, so of two writers that
    -- came together the second finds what the first has just made.
    -- Two IFs: conditions of one IF may all be read, and a run that must make the views anyway would wait for whoever holds one of them.
    -- The text of the view, not the list of dependencies: that one is locked while anybody changes another view.
    IF @OnlyIfChanged = 1 AND @tid IS NOT NULL AND @clash IS NULL AND @scopeDiff = 0
    IF EXISTS (SELECT 1 FROM rpt.ViewFingerprint AS s
                    WHERE s.Kind = 'S' AND s.Id = @tid AND s.Fingerprint = @tfp
                      AND s.ViewsSig = rpt.fn_ViewsSig((SELECT g2.ViewName AS n FROM @groups AS g2 WHERE g2.TemplateId = @tid FOR JSON PATH)))
       AND NOT EXISTS (SELECT 1 FROM @groups AS gg
                        WHERE gg.TemplateId = @tid AND CHARINDEX(N'rpt.ViewSlot', OBJECT_DEFINITION(OBJECT_ID(N'rpt.' + QUOTENAME(gg.ViewName), N'V'))) > 0
                          AND NOT EXISTS (SELECT 1 FROM rpt.ViewSlot AS vs WHERE vs.ViewName = gg.ViewName))
    BEGIN
        -- Nothing to do here, but an earlier run that still goes has read another state and must not write it.
        IF EXISTS (SELECT 1 FROM rpt.ViewFingerprint AS w WHERE w.Kind = 'W' AND w.Id = @tid)
            DELETE FROM rpt.ViewFingerprint WHERE Kind = 'W' AND Id = @tid;
        COMMIT TRANSACTION;
        INSERT INTO @result (ViewName, Action, Warning)
        SELECT LEFT(gg.ViewName, 128), N'Skipped', rpt.fn_NamesLeftOutOf(LEFT(gg.ViewName, 128)) FROM @groups AS gg WHERE gg.TemplateId = @tid;
        IF @Nested = 1
            SET @ResultJson = (SELECT ViewName, Action, Warning FROM @result FOR JSON PATH, INCLUDE_NULL_VALUES);
        ELSE
            SELECT ViewName, Action, Warning FROM @result ORDER BY ViewName;
        RETURN;
    END

    IF @OnlyIfChanged = 1 AND @TemplateVersionId IS NULL
       AND @fp = (SELECT CONVERT(varchar(64), ep.value) FROM sys.extended_properties AS ep
                   WHERE ep.class = 3 AND ep.major_id = SCHEMA_ID(N'rpt') AND ep.minor_id = 0 AND ep.name = @fpName)
       AND NOT EXISTS (SELECT 1 FROM @groups AS gg WHERE OBJECT_ID(N'rpt.' + QUOTENAME(gg.ViewName), N'V') IS NULL)
       -- perf-report-views-job-blocks-recalc (review HIGH): no template's views were written by anything else since this generator.
       AND NOT EXISTS (SELECT 1 FROM (SELECT DISTINCT TemplateId FROM @groups) AS gt
                        WHERE NOT EXISTS (SELECT 1 FROM rpt.ViewFingerprint AS s
                                           WHERE s.Kind = 'S' AND s.Id = gt.TemplateId
                                             AND s.ViewsSig = rpt.fn_ViewsSig((SELECT g2.ViewName AS n FROM @groups AS g2 WHERE g2.TemplateId = gt.TemplateId FOR JSON PATH))))
       -- ✎ D-573: і вʼюха «місяць - рядок» кожної (ім'я - правило rpt.usp_GenerateMonthView).
       AND NOT EXISTS (SELECT 1 FROM @groups AS gg
                        WHERE OBJECT_ID(N'rpt.' + QUOTENAME(CASE WHEN LEN(gg.ViewName) + 2 > 128
                                                                 THEN LEFT(gg.ViewName + N'_m', 115) + N'_' + LEFT(CONVERT(varchar(64), HASHBYTES('SHA2_256', gg.ViewName + N'_m'), 2), 12)
                                                                 ELSE gg.ViewName + N'_m' END)) IS NULL)
       -- Q-17.slotmap: a view that reads the slot map has its rpt.ViewSlot rows (otherwise regenerate, do not skip).
       AND NOT EXISTS (SELECT 1 FROM @groups AS gg
                         JOIN sys.sql_expression_dependencies AS dep
                           ON dep.referencing_id = OBJECT_ID(N'rpt.' + QUOTENAME(gg.ViewName), N'V') AND dep.referenced_id = OBJECT_ID(N'rpt.ViewSlot', N'U')
                        WHERE NOT EXISTS (SELECT 1 FROM rpt.ViewSlot AS vs WHERE vs.ViewName = gg.ViewName))
    BEGIN
        -- One row for all of them; the views without room for names in it as JSON of v (view), w (what was said).
        SELECT CAST(N'' AS sysname) AS ViewName, CAST(N'Skipped' AS nvarchar(16)) AS Action,
               (SELECT x.v, x.w FROM (SELECT gg.ViewName AS v, rpt.fn_NamesLeftOutOf(LEFT(gg.ViewName, 128)) AS w FROM @groups AS gg) AS x
                 WHERE x.w IS NOT NULL ORDER BY x.v FOR JSON PATH) AS Warning;
        RETURN;
    END

    -- B126: «усі шаблони» - знімок вище лише для пропуску й переліку; кожен шаблон - вкладеним викликом з версією (замок шаблону,
    -- стан читається під ним). Помилки 50409/50422 шаблону не зупиняють решти (як і раніше - кидаються наприкінці); системна
    -- помилка (напр. 208 без arc.*) обриває прогін, як і раніше.
    IF @TemplateVersionId IS NULL
    BEGIN
        DECLARE @dTid int, @dAnchor int, @dCode nvarchar(64), @dJson nvarchar(max), @dNo int, @dMsg nvarchar(2048);
        DECLARE @dClash nvarchar(2048), @dFail nvarchar(2048), @dBusy int = 0, @dBlocked int = 0, @dWait int = COALESCE(@LockTimeoutMs, 15000);
        DECLARE @sfp TABLE (TemplateId int NOT NULL PRIMARY KEY, Fingerprint varchar(64) NOT NULL);
        IF @OnlyIfChanged = 1
            INSERT INTO @sfp (TemplateId, Fingerprint)
            SELECT f.Id, f.Fingerprint FROM rpt.fn_ViewsFingerprintOf(@MonthRouting) AS f
              JOIN rpt.ViewFingerprint AS s ON s.Kind = 'S' AND s.Id = f.Id AND s.Fingerprint = f.Fingerprint
             WHERE f.Kind = 'S';
        DECLARE cur_tpl CURSOR LOCAL STATIC FOR   -- as cur_views below
            SELECT TemplateId, MIN(TemplateVersionId), MIN(TemplateCode) FROM @gt GROUP BY TemplateId ORDER BY TemplateId;
        OPEN cur_tpl;
        FETCH NEXT FROM cur_tpl INTO @dTid, @dAnchor, @dCode;
        WHILE @@FETCH_STATUS = 0
        BEGIN
            SELECT @dJson = NULL, @dNo = NULL, @dMsg = NULL;
            -- perf-report-views-job-blocks-recalc (AC-2): template fingerprint unchanged and all its views exist - no call.
            IF EXISTS (SELECT 1 FROM @sfp AS f JOIN rpt.ViewFingerprint AS s ON s.Kind = 'S' AND s.Id = f.TemplateId
                        WHERE f.TemplateId = @dTid
                          AND s.ViewsSig = rpt.fn_ViewsSig((SELECT g2.ViewName AS n FROM @groups AS g2 WHERE g2.TemplateId = @dTid FOR JSON PATH)))
               AND NOT EXISTS (SELECT 1 FROM @groups AS gg
                                WHERE gg.TemplateId = @dTid
                                  AND (OBJECT_ID(N'rpt.' + QUOTENAME(gg.ViewName), N'V') IS NULL
                                       OR OBJECT_ID(N'rpt.' + QUOTENAME(CASE WHEN LEN(gg.ViewName) + 2 > 128
                                                                            THEN LEFT(gg.ViewName + N'_m', 115) + N'_' + LEFT(CONVERT(varchar(64), HASHBYTES('SHA2_256', gg.ViewName + N'_m'), 2), 12)
                                                                            ELSE gg.ViewName + N'_m' END)) IS NULL
                                       OR (EXISTS (SELECT 1 FROM sys.sql_expression_dependencies AS dep
                                                    WHERE dep.referencing_id = OBJECT_ID(N'rpt.' + QUOTENAME(gg.ViewName), N'V')
                                                      AND dep.referenced_id = OBJECT_ID(N'rpt.ViewSlot', N'U'))
                                           AND NOT EXISTS (SELECT 1 FROM rpt.ViewSlot AS vs WHERE vs.ViewName = gg.ViewName))))
            BEGIN
                INSERT INTO @result (ViewName, Action, Warning)
                SELECT LEFT(gg.ViewName, 128), N'Skipped', rpt.fn_NamesLeftOutOf(LEFT(gg.ViewName, 128)) FROM @groups AS gg WHERE gg.TemplateId = @dTid;
                FETCH NEXT FROM cur_tpl INTO @dTid, @dAnchor, @dCode;
                CONTINUE;
            END
            BEGIN TRY
                EXEC rpt.usp_GenerateStableViews @TemplateVersionId = @dAnchor, @MonthRouting = @MonthRouting, @OnlyIfChanged = @OnlyIfChanged,
                     @LockTimeoutMs = @dWait, @Nested = 1, @ResultJson = @dJson OUTPUT, @ErrorNumber = @dNo OUTPUT,
                     @ErrorMessage = @dMsg OUTPUT, @DdlLockTimeoutMs = @ddlWait;
            END TRY
            BEGIN CATCH
                IF XACT_STATE() = -1 OR @@TRANCOUNT > @entryTran
                    ROLLBACK TRANSACTION;
                THROW;
            END CATCH

            INSERT INTO @result (ViewName, Action, Warning)
            SELECT j.ViewName, j.Action, j.Warning
              FROM OPENJSON(COALESCE(@dJson, N'[]')) WITH (ViewName sysname, Action nvarchar(16), Warning nvarchar(2000)) AS j;
            IF @dNo IN (50423, 50424)
            BEGIN
                -- 50423 - замок шаблону в іншого записувача (той сам запише свіжий стан): Busy. PSS-10: 50424 - DDL не дочекався
                -- Sch-M за читачами, шаблон лишився старим і сам НЕ допишеться: Blocked (застосунок повторить задачу).
                IF @dNo = 50423 SET @dBusy += 1; ELSE SET @dBlocked += 1;
                -- Ім'я - префікс стабільних вʼюх шаблону за тим самим правилом очищення (не-[A-Za-z0-9_] -> '_').
                SET @raw = CONCAT(N'v_', @dCode, N'_');
                SET @pos = PATINDEX(N'%[^A-Za-z0-9_]%', @raw COLLATE Latin1_General_BIN2);
                WHILE @pos > 0
                BEGIN
                    SET @raw = STUFF(@raw, @pos, 1, N'_');
                    SET @pos = PATINDEX(N'%[^A-Za-z0-9_]%', @raw COLLATE Latin1_General_BIN2);
                END
                INSERT INTO @result VALUES (LEFT(@raw, 128), CASE WHEN @dNo = 50423 THEN N'Busy' ELSE N'Blocked' END, LEFT(@dMsg, 2000));
            END
            ELSE IF @dNo = 50409
                SET @dClash = COALESCE(@dClash, @dMsg);
            ELSE IF @dNo = 50422
                SET @dFail = COALESCE(@dFail, @dMsg);

            FETCH NEXT FROM cur_tpl INTO @dTid, @dAnchor, @dCode;
        END
        CLOSE cur_tpl;
        DEALLOCATE cur_tpl;

        -- Something waits: the caller repeats the run, and the error comes up when nothing waits any more (as an error now it would end the repeats).
        IF @dBusy + @dBlocked > 0
        BEGIN
            INSERT INTO @result (ViewName, Action, Warning)
            SELECT N'v_', N'Failed', LEFT(x.Msg, 2000) FROM (VALUES (@dClash), (@dFail)) AS x (Msg) WHERE x.Msg IS NOT NULL;
            SELECT @dClash = NULL, @dFail = NULL;
        END
        -- The rows first, the error behind them: what the other tables left out is told as well (F238).
        IF @dClash IS NOT NULL OR @dFail IS NOT NULL
            SELECT ViewName, Action, Warning FROM @result ORDER BY ViewName;
        IF @dClash IS NOT NULL
            THROW 50409, @dClash, 1;

        -- Q-17.slotmap: map rows of views that no longer exist are removed (full generation only).
        DELETE FROM rpt.ViewSlot WHERE OBJECT_ID(N'rpt.' + QUOTENAME(ViewName), N'V') IS NULL;
        -- B129 (D-534, примітка аудиту №3): рядки скоупів шаблону, якого більше немає (застосунок видаляє лише чернетки версій,
        -- тож шаблон зникає тільки прямим SQL). Номери скоупів не перевикористовуються в межах шаблону, а Id шаблону - identity
        -- (новий шаблон старого Id не отримає), тож прибрати ВСІ рядки неіснуючого шаблону узгоджено; ці рядки ніхто не пише.
        DELETE FROM rpt.ViewProjectScope WHERE NOT EXISTS (SELECT 1 FROM cfg.Template AS t WHERE t.Id = TemplateId);
        DELETE FROM rpt.ViewScopeSig WHERE NOT EXISTS (SELECT 1 FROM cfg.Template AS t WHERE t.Id = TemplateId);
        DELETE FROM rpt.ViewFingerprint WHERE Kind IN ('S', 'W') AND NOT EXISTS (SELECT 1 FROM cfg.Template AS t WHERE t.Id = rpt.ViewFingerprint.Id);
        DELETE FROM rpt.ViewFingerprint WHERE Kind = 'T' AND NOT EXISTS (SELECT 1 FROM cfg.TableDef AS td WHERE td.Id = rpt.ViewFingerprint.Id);

        IF @dFail IS NOT NULL
            THROW 50422, @dFail, 1;

        -- Відбиток - лише коли згенеровано ВСІ шаблони (пропущений через замок - повторить наступний старт).
        IF @dBusy = 0 AND @dBlocked = 0
        BEGIN TRY
            IF EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 3 AND major_id = SCHEMA_ID(N'rpt') AND minor_id = 0 AND name = @fpName)
                SET @fpSql = N'sys.sp_updateextendedproperty';
            ELSE
                SET @fpSql = N'sys.sp_addextendedproperty';
            -- The property belongs to the schema: writing it waits for everyone who is just building a plan for a view of rpt, and all who come after
            -- wait behind it. One second, no more; without it the next run asks each template apart and finds nothing to do.
            SET @fpSql = N'SET LOCK_TIMEOUT 1000; EXEC ' + @fpSql + N' @name = @n, @value = @v, @level0type = N''SCHEMA'', @level0name = N''rpt'';';
            EXEC sys.sp_executesql @fpSql, N'@n sysname, @v varchar(64)', @n = @fpName, @v = @fp;
        END TRY
        BEGIN CATCH
            SET @fp = @fp;
        END CATCH

        SELECT ViewName, Action, Warning FROM @result ORDER BY ViewName;
        RETURN;
    END

    DECLARE @g int, @header nvarchar(400), @view sysname, @tids nvarchar(max), @sheetCase nvarchar(max), @verCase nvarchar(max), @wfCase nvarchar(max);
    DECLARE @select nvarchar(max), @selectText nvarchar(max), @joins nvarchar(max), @sql nvarchar(max), @existing nvarchar(max), @message nvarchar(2048);
    -- R-1 (D-498): shared SELECT head and FROM..WHERE tail; the archive tail is the same text with three tables replaced by arc.*.
    DECLARE @selHeadB1 nvarchar(max), @selHeadB2 nvarchar(max);
    DECLARE @selHead nvarchar(max), @tail nvarchar(max), @tailArc nvarchar(max);
    DECLARE @marker nvarchar(64) = N'-- Згенеровано rpt.usp_GenerateStableViews';
    DECLARE @failure nvarchar(2048), @warning nvarchar(2000);
    DECLARE @seq int, @colCode nvarchar(64), @colType tinyint, @isMonth bit, @monthNo tinyint, @conflict bit, @ids nvarchar(max), @pred nvarchar(max);
    DECLARE @n int, @plainCnt int, @plainAgg nvarchar(max), @valueCol nvarchar(max), @valueColRv nvarchar(max), @numRef nvarchar(max), @strRef nvarchar(max), @raw1 nvarchar(64);
    DECLARE @routedGroup bit, @routed bit, @layoutOk bit, @monthMask int, @needAnchor bit, @ownerRows nvarchar(max), @ownerCells nvarchar(max);
    DECLARE @agg nvarchar(max), @aggBody nvarchar(max), @famAgg nvarchar(max), @pkExpr nvarchar(16), @fromSql nvarchar(max), @rowApply nvarchar(max);
    DECLARE @selectRv nvarchar(max), @selectTextRv nvarchar(max), @rvIds nvarchar(max), @rvApply nvarchar(max), @rvAgg nvarchar(max), @rvPack nvarchar(max), @rvExprs nvarchar(max);
    DECLARE @late TABLE (Seq int NOT NULL PRIMARY KEY, Ids nvarchar(max) NOT NULL);   -- F60
    DECLARE @lateJoin nvarchar(max);
    DECLARE @held nvarchar(max), @stateJoin nvarchar(max), @ownerState nvarchar(max);   -- R4: as in the _vN proc
    DECLARE @rvPred bit, @rvRef nvarchar(8), @conflictCodes nvarchar(1500), @hasText bit, @hasId bit, @extra int;
    DECLARE @limText int, @lastRc bit;   -- B6 L8 / B170: column budget; Rc of the latest version of the code
    -- RS (копії аркушів): службові колонки _SheetCopyOrdinal/_SheetDisplayName — у КІНЦІ списку (адитивні).
    DECLARE @sheetNameCase nvarchar(max), @copyCols nvarchar(max), @rowCols nvarchar(max), @sheetGroupJoin nvarchar(max), @links nvarchar(max), @nameCols nvarchar(max), @nameJoins nvarchar(max), @namesOut nvarchar(1500), @lead nvarchar(20) = N',
       ';
    -- Q-17.slotmap: як у rpt.usp_GenerateTemplateViews - агрегати за слотом і бажані рядки rpt.ViewSlot (усі Id коду й аліасів).
    DECLARE @plainAggS nvarchar(max), @scAggS nvarchar(max), @vnLit nvarchar(300), @useSlots bit, @mapDiff bit, @ddl bit, @slotAgg nvarchar(max);
    DECLARE @mCodes nvarchar(max), @mNeed bit, @mAction nvarchar(16);   -- ✎ D-573: вʼюха _m
    DECLARE @mf TABLE (Code nvarchar(128) NOT NULL, Name nvarchar(128) NOT NULL, Mo tinyint NOT NULL, Born int NOT NULL, PRIMARY KEY (Code, Name));   -- rpt.fn_MonthNames
    DECLARE @slot TABLE (ColumnDefId int NOT NULL, Slot int NOT NULL, Mo int NULL, Scope int NOT NULL DEFAULT 0, PRIMARY KEY (ColumnDefId, Slot, Scope));
    -- B129: Id коду з аліасами по скоупах (0 - безумовно; s - надлишок понад 0, лише для проєктів скоупу s), шаблон предиката
    -- з маркером #c# (колонка Id: x./q.ColumnDefId), предикат рядків R-2 і вираз скоупу рядка для мапи слотів.
    DECLARE @cid TABLE (Scope int NOT NULL, ColId int NOT NULL, PRIMARY KEY (Scope, ColId));
    DECLARE @extraTpl nvarchar(max), @inTpl nvarchar(max), @predTpl nvarchar(max), @allIds nvarchar(max), @rowScope nvarchar(max), @baseTids nvarchar(max);
    DECLARE @scopeD nvarchar(max), @scopeC nvarchar(max), @anyExtra bit, @spJoin nvarchar(400), @scExpr nvarchar(300);
    -- Z2: скоуп рядка - з rpt.ViewProjectScope за проєктом рядка (немає рядка - 0): ОДНЕ зʼєднання на рядок (vsc у FROM), а не
    -- підзапит на кожну комірку в apply (заміряно: x2,5 логічних читань маршрутизованої вʼюхи).
    SET @scExpr = N'COALESCE(vsc.Scope, 0)';
    -- D-474: група з версіями різної маршрутизації (прапор OFF, Layout = 1 лише в частини версій) - @mixedGuard обмежує
    -- значення власника (fam) рядками маршрутизованих версій (@routedTids); без змішування - порожній (текст як до D-474).
    DECLARE @routedTids nvarchar(max), @mixedGuard nvarchar(max);

    -- Columns of one group: one row per ColumnDef (all versions), then one row per code.
    -- D-474: Routed - версія колонки маршрутизується (Mo у мапі слотів - лише для Id маршрутизованих версій).
    DECLARE @ci TABLE (ColId int NOT NULL PRIMARY KEY, Code nvarchar(64) NOT NULL, DataType tinyint NOT NULL, Fam tinyint NOT NULL,
                       IsMonth bit NOT NULL, MonthNo tinyint NULL, Ord bigint NOT NULL, Routed bit NOT NULL, Rc bit NOT NULL, YearVersion bit NOT NULL,
                       INDEX IX_ci_Code (Code));
    -- ✎ L5 (як у rpt.usp_GenerateTemplateViews): @rcCol - колонка маршрутизована обчислювана (Mo - лише в Id версій з Rc = 1);
    -- @rcSlots - їхні слоти (поза sc); @rcTids / @owner - рядки, що читають власника: місячний проєкт, оригінал аркуша і (група
    -- змішана) таблиця версії з Layout = 1; @orv* - числа прогонів власників (L5b).
    DECLARE @rcIn bit, @noSc bit, @rcCol bit, @rcSlots nvarchar(max), @rcTids nvarchar(max), @owner nvarchar(max), @orvIds nvarchar(max),
            @orvPack nvarchar(max), @orvExprs nvarchar(max), @orvText nvarchar(max);
    -- ✎ PERF (B-rpt 23.11): ознаки коду (тип / місяць / Rc ОСТАННЬОЇ версії, конфлікт родин, зайнятість імен <Код>_Text і
    -- <Код>_Id) і Id коду з аліасами (@cidAll) рахуються НАБОРОМ до циклу: запити до змінних-таблиць на кожну колонку
    -- сканували їх цілком (оцінка 1 рядок) - 2215 колонок давали 12 с.
    DECLARE @cols TABLE (Seq int IDENTITY(1, 1) PRIMARY KEY, Code nvarchar(64) NOT NULL, FirstOrd bigint NOT NULL,
                         LastType tinyint NULL, LastIsMonth bit NULL, LastMonthNo tinyint NULL, LastRc bit NULL, Conflict bit NULL,
                         TextTaken bit NULL, IdTaken bit NULL);
    DECLARE @cidAll TABLE (Seq int NOT NULL, Scope int NOT NULL, ColId int NOT NULL, PRIMARY KEY (Seq, Scope, ColId));
    -- ✎ PERF (B-rpt 23.11): фрагменти тексту колонки - рядком на колонку (Seq), склеюються ОДИН раз після циклу (FOR XML PATH,
    -- D-101). Дописування до nvarchar(max) у циклі копіює весь рядок щоразу: 1036 колонок - 16,6 с, 2000 - хвилини (квадратично+).
    -- Порядок і байти тексту ті самі: фрагменти йдуть за Seq, як і раніше йшли дописування.
    DECLARE @acc TABLE (Seq int NOT NULL PRIMARY KEY, N int NOT NULL, Raw1 nvarchar(32) NOT NULL, IsNum bit NOT NULL, HasText bit NOT NULL,
                        Typed bit NOT NULL, HasId bit NOT NULL, Sel nvarchar(max) NOT NULL, SelText nvarchar(max) NOT NULL, SelRv nvarchar(max) NOT NULL,
                        SelTextRv nvarchar(max) NOT NULL, PlainAgg nvarchar(max) NOT NULL, PlainAggS nvarchar(max) NOT NULL,
                        ScAggS nvarchar(max) NOT NULL, FamAgg nvarchar(max) NOT NULL, RvIds nvarchar(max) NOT NULL, RvAgg nvarchar(max) NOT NULL,
                        RvPack nvarchar(max) NOT NULL, RvExprs nvarchar(max) NOT NULL, OrvIds nvarchar(max) NOT NULL,
                        OrvPack nvarchar(max) NOT NULL, OrvExprs nvarchar(max) NOT NULL, RcSlots nvarchar(max) NOT NULL,
                        ConflictCodes nvarchar(max) NOT NULL);
    -- RPT-STABLE Part B: code aliases of one group from the persisted rename map (cfg.ColumnRename): a renamed column is
    -- exposed under BOTH names, each reading the data of every id of the whole alias class (transitive closure).
    DECLARE @alias TABLE (Scope int NOT NULL, Code nvarchar(64) NOT NULL, Other nvarchar(64) NOT NULL, PRIMARY KEY (Scope, Code, Other));

    -- rpt-wide-view-row-size: the row of the view is too wide - its numbers go in blocks; the texts around the lists of the layers (N'' = as before).
    DECLARE @vc nvarchar(max), @blk bit, @size int, @famHead nvarchar(max), @famTail nvarchar(300), @pcHead nvarchar(max), @pcTail nvarchar(100), @scHead nvarchar(max),
            @rvHead nvarchar(max), @rvTail nvarchar(100), @rvSlot nvarchar(500), @orvTail nvarchar(100), @orvEnd nvarchar(100);
    -- The view beside (rpt.fn_BlockViewName), for a view whose own row would not fit: @blkCol - number columns: block, place in it, expression.
    DECLARE @beside nvarchar(130), @besideSql nvarchar(max), @besideOld nvarchar(max), @besideMark nvarchar(100), @besideSel nvarchar(max), @besideDiff bit, @tight nvarchar(600);
    -- Grp - month * 10 + kind: only such columns share a block. @oldSlot, @newSlot - the map in rpt.ViewSlot before and after (Mo = Grp; Scope 1 -
    -- a place whose column is gone: it stays empty and is not given to another). @besideTok - part of the names of the blocks.
    DECLARE @blkCol TABLE (Seq int NOT NULL PRIMARY KEY, Code nvarchar(64) NOT NULL, Grp int NOT NULL, Slot int NULL, Expr nvarchar(max) NOT NULL);
    DECLARE @oldSlot TABLE (ColumnDefId int NOT NULL, Slot int NOT NULL, Grp int NOT NULL, Gone int NOT NULL, Code nvarchar(64) NULL, PRIMARY KEY (ColumnDefId, Slot));
    DECLARE @newSlot TABLE (ColumnDefId int NOT NULL, Slot int NOT NULL, Grp int NOT NULL, Gone int NOT NULL, Code nvarchar(64) NULL, PRIMARY KEY (ColumnDefId, Slot));
    DECLARE @besideTok nvarchar(20), @besideMap nvarchar(100);
    DECLARE @changeBeside TABLE (No int NOT NULL PRIMARY KEY);
    DECLARE @change TABLE (No int IDENTITY(1, 1) PRIMARY KEY, ViewName sysname NOT NULL, Header nvarchar(400) NULL, Ddl nvarchar(max) NULL,
                           MapDiff bit NOT NULL, MonthCodes nvarchar(max) NULL);
    DECLARE @changeSlot TABLE (ViewName sysname NOT NULL, ColumnDefId int NOT NULL, Slot int NOT NULL, Mo int NULL, Scope int NOT NULL,
                               PRIMARY KEY (ViewName, ColumnDefId, Slot, Scope));
    DECLARE @changeNo int, @fetched int, @cGroup int, @cView sysname, @cHeader nvarchar(400), @cSql nvarchar(max), @cMapDiff bit, @cCodes nvarchar(max);
    DECLARE @tableKey int, @tableSig varchar(64), @ddlStart datetime2(3), @ddlSpent int = 0, @errNo int, @errView sysname, @waitNo int, @changed bit, @kept bit = 0;
    DECLARE @waiting TABLE (No int IDENTITY(1, 1) PRIMARY KEY, ViewName sysname NOT NULL);

    -- @each: a transaction for each table; otherwise the one that took the lock above stays open to the end (all together, or the caller's).
    DECLARE @each bit = CASE WHEN @entryTran = 0 AND @whole = 0 THEN 1 ELSE 0 END, @taken bit = 0, @token varchar(64) = CONVERT(varchar(64), NEWID());
    IF @each = 1
    BEGIN
        UPDATE rpt.ViewFingerprint SET Fingerprint = @token WHERE Kind = 'W' AND Id = @tid;
        IF @@ROWCOUNT = 0
            INSERT INTO rpt.ViewFingerprint (Kind, Id, Fingerprint, ViewsSig) VALUES ('W', @tid, @token, '');
        COMMIT TRANSACTION;
    END

    -- F60: read once for the whole run, after the fingerprints: a version published meanwhile makes the next run generate again.
    DECLARE @added TABLE (TableDefId int NOT NULL, ColumnDefId int NOT NULL PRIMARY KEY, Code nvarchar(100) COLLATE DATABASE_DEFAULT NOT NULL);
    INSERT INTO @added (TableDefId, ColumnDefId, Code) SELECT n.TableDefId, n.ColumnDefId, n.Code FROM rpt.fn_ColumnsAddedLaterOf(@tid) AS n;
    DECLARE cur_views CURSOR LOCAL STATIC FOR   -- a rollback closes any other kind
        SELECT GroupId, Header, ViewName FROM @groups ORDER BY GroupId;
    OPEN cur_views;
    FETCH NEXT FROM cur_views INTO @g, @header, @view;
    SET @fetched = @@FETCH_STATUS;
    WHILE @fetched = 0
    BEGIN
        IF @each = 1
        BEGIN
            BEGIN TRANSACTION;
            EXEC @lockRc = sys.sp_getapplock @Resource = @lockRes, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = @lockWait;
            IF @lockRc < 0 OR NOT EXISTS (SELECT 1 FROM rpt.ViewFingerprint AS w WHERE w.Kind = 'W' AND w.Id = @tid AND w.Fingerprint = @token)
            BEGIN
                ROLLBACK TRANSACTION;
                SET @taken = 1;
                BREAK;
            END
        END
        -- Done by a run that could not finish the template, and nothing changed since. Two IFs, as for the template above.
        IF @OnlyIfChanged = 1 AND @whole = 0
        IF EXISTS (SELECT 1 FROM rpt.ViewFingerprint AS s
                    WHERE s.Kind = 'T' AND s.Id = (SELECT MIN(x.TableDefId) FROM @gt AS x WHERE x.GroupId = @g) AND s.Fingerprint = @tfp
                      AND s.ViewsSig = rpt.fn_ViewsSig((SELECT @view AS n FOR JSON PATH)))
        BEGIN
            INSERT INTO @result VALUES (@view, N'Skipped', rpt.fn_NamesLeftOutOf(@view));
            GOTO next_group;
        END
        SELECT @select = N'', @selectText = N'', @joins = N'', @n = 0, @plainCnt = 0, @plainAgg = N'', @ownerRows = N'', @ownerCells = N'',
               @monthMask = 0, @needAnchor = 0, @famAgg = N'', @selectRv = N'', @selectTextRv = N'', @rvIds = N'', @rvApply = N'',
               @rvAgg = N'', @rvPack = N'', @rvExprs = N'', @rowApply = N'', @conflictCodes = N'', @extra = 0,
               @plainAggS = N'', @scAggS = N'', @vnLit = N'N''' + REPLACE(@view, N'''', N'''''') + N'''';
        DELETE FROM @slot;
        SET @anyExtra = 0;
        DELETE FROM @ci;
        DELETE FROM @cols;
        DELETE FROM @acc;
        DELETE FROM @gx;
        DELETE FROM @gxs;
        INSERT INTO @gxs (Scope, TableDefId)
        SELECT sc.Scope, x.TableDefId FROM @scopes AS sc JOIN @gt AS x
            ON x.GroupId = @g OR x.GroupId IN (SELECT l.Other FROM @glink AS l WHERE l.Scope = sc.Scope AND l.GroupId = @g);
        INSERT INTO @gx (TableDefId) SELECT DISTINCT TableDefId FROM @gxs;
        -- B129: рядки таблиць, повʼязаних лише в скоупі s (R-2 за проєктною парою), - лише для проєктів скоупу s.
        SET @baseTids = STUFF((SELECT N',' + CAST(TableDefId AS nvarchar(10)) FROM @gxs WHERE Scope = 0 ORDER BY TableDefId
                               FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 1, N'');
        SET @rowScope = (SELECT N' OR (ti.TableDefId IN (' + STUFF((SELECT N',' + CAST(e.TableDefId AS nvarchar(10)) FROM @gxs AS e
                                         WHERE e.Scope = sc.Scope AND NOT EXISTS (SELECT 1 FROM @gxs AS z WHERE z.Scope = 0 AND z.TableDefId = e.TableDefId)
                                         ORDER BY e.TableDefId FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 1, N'')
                                + N') AND ' + @scExpr + N' = ' + CAST(sc.Scope AS nvarchar(10)) + N')'
                           FROM @scopes AS sc
                          WHERE sc.Scope > 0 AND EXISTS (SELECT 1 FROM @gxs AS e WHERE e.Scope = sc.Scope
                                                             AND NOT EXISTS (SELECT 1 FROM @gxs AS z WHERE z.Scope = 0 AND z.TableDefId = e.TableDefId))
                          ORDER BY sc.Scope FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)');

        SET @tids = STUFF((SELECT N',' + CAST(TableDefId AS nvarchar(10)) FROM @gt WHERE TableDefId IN (SELECT TableDefId FROM @gx) ORDER BY TableDefId
                           FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 1, N'');
        -- b14 (D-579, review L-7): year-scoped tables of the group - PerPeriodInstance (3) in a YearWithMonthColumns version (Rc).
        DECLARE @ysTids nvarchar(max) = STUFF((SELECT N',' + CAST(TableDefId AS nvarchar(10)) FROM @gt
                           WHERE TableDefId IN (SELECT TableDefId FROM @gx) AND LayoutKind = 3 AND Rc = 1 ORDER BY TableDefId
                           FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 1, N'');
        DECLARE @lateTids nvarchar(max) = STUFF((SELECT N',' + CAST(x.TableDefId AS nvarchar(10))
                            FROM @gt AS x JOIN cfg.TemplateVersion AS ltv ON ltv.Id = x.TemplateVersionId AND ltv.WorkflowMode <> 1
                           WHERE x.TableDefId IN (SELECT TableDefId FROM @gx) AND x.Rc = 0 ORDER BY x.TableDefId
                           FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 1, N'');
        SET @sheetCase = N'CASE ti.TableDefId' + (SELECT N' WHEN ' + CAST(TableDefId AS nvarchar(10)) + N' THEN ' + CAST(SheetDefId AS nvarchar(10))
                           FROM @gt WHERE TableDefId IN (SELECT TableDefId FROM @gx) ORDER BY TableDefId FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)') + N' END';
        SET @verCase = N'CAST(CASE ti.TableDefId' + (SELECT N' WHEN ' + CAST(TableDefId AS nvarchar(10)) + N' THEN N' + QUOTENAME(VersionText, '''')
                           FROM @gt WHERE TableDefId IN (SELECT TableDefId FROM @gx) ORDER BY TableDefId FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)') + N' END AS nvarchar(20))';
        -- B138: режим погодження версії таблиці рядка (літерал: опублікована версія незмінна; зміна - через відбиток).
        SET @wfCase = N'CAST(CASE ti.TableDefId' + (SELECT N' WHEN ' + CAST(x.TableDefId AS nvarchar(10)) + N' THEN ' + CAST(wtv.WorkflowMode AS nvarchar(3))
                           FROM @gt AS x JOIN cfg.TemplateVersion AS wtv ON wtv.Id = x.TemplateVersionId
                           WHERE x.TableDefId IN (SELECT TableDefId FROM @gx) ORDER BY x.TableDefId FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)') + N' END AS tinyint)';

        -- Month routing needs the MonthsInColumns layout (0). The version of the ROW decides, not all versions of the table: an older
        -- version with another layout keeps its own cells (@mixedGuard, @owner), the rows of the routed versions take the owner's.
        -- D-474: and at least one routed version (flag ON = all versions; flag OFF = versions with Layout = 1). Flag ON or no
        -- Layout = 1 version: exactly as before D-474.
        SET @routedGroup = CASE WHEN EXISTS (SELECT 1 FROM @gt WHERE TableDefId IN (SELECT TableDefId FROM @gx) AND Routed = 1 AND LayoutKind = 0) THEN 1 ELSE 0 END;
        -- D-474: mixed group (some versions not routed) - owner values (fam) only for the rows of the routed versions; a row of a
        -- non-routed version keeps its own copy even when the same document has a routed-version instance in that year.
        SET @routedTids = STUFF((SELECT N',' + CAST(TableDefId AS nvarchar(10)) FROM @gt WHERE TableDefId IN (SELECT TableDefId FROM @gx) AND Routed = 1 AND LayoutKind = 0 ORDER BY TableDefId
                                 FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 1, N'');
        SET @mixedGuard = CASE WHEN @routedGroup = 1 AND EXISTS (SELECT 1 FROM @gt WHERE TableDefId IN (SELECT TableDefId FROM @gx) AND (Routed = 0 OR LayoutKind <> 0))
                               THEN N' AND ti.TableDefId IN (' + @routedTids + N')' ELSE N'' END;
        -- ✎ L5: рядки, що читають власника обчислюваних колонок; таблиці версій з Layout = 1 - умовою лише в змішаній групі.
        SET @rcTids = STUFF((SELECT N',' + CAST(TableDefId AS nvarchar(10)) FROM @gt WHERE TableDefId IN (SELECT TableDefId FROM @gx) AND Rc = 1 AND LayoutKind = 0 ORDER BY TableDefId
                             FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 1, N'');
        SET @owner = N'p.PeriodKind = 0 AND ti.SheetCopyId IS NULL'
                   + CASE WHEN EXISTS (SELECT 1 FROM @gt WHERE TableDefId IN (SELECT TableDefId FROM @gx) AND (Rc = 0 OR LayoutKind <> 0))
                          THEN N' AND ti.TableDefId IN (' + COALESCE(@rcTids, N'0') + N')' ELSE N'' END;
        SELECT @rcSlots = N'', @orvIds = N'', @orvPack = N'', @orvExprs = N'', @orvText = N'';
        SELECT @blk = 0, @famHead = N'', @famTail = N'', @pcHead = N'', @pcTail = N'', @scHead = N'', @rvHead = N'', @rvTail = N'', @rvSlot = N'', @orvTail = N'', @orvEnd = N'';
        SELECT @beside = rpt.fn_BlockViewName(@view), @besideSql = NULL, @tight = NULL;
        DELETE FROM @blkCol;
        DELETE FROM @oldSlot;
        DELETE FROM @newSlot;
        -- ✎ P5: прив'язки з предикатом - живі АБО знімка заархівованого періоду (архівна гілка читає знімок тією самою формою rv).
        SET @rvPred = CASE WHEN EXISTS (SELECT 1 FROM cfg.CalculationBinding AS cb JOIN @gt AS x ON x.TableDefId = cb.TableDefId
                                         WHERE x.TableDefId IN (SELECT TableDefId FROM @gx) AND cb.IsActive = 1 AND REPLACE(cb.MatchJson, CHAR(32), N'') <> N'{}')
                                 OR EXISTS (SELECT 1 FROM arc.CalcSnapshotBinding AS sb JOIN @gt AS x ON x.TableDefId = sb.TableDefId
                                             WHERE x.TableDefId IN (SELECT TableDefId FROM @gx) AND sb.IsActive = 1 AND REPLACE(sb.MatchJson, CHAR(32), N'') <> N'{}'
                                               AND EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS sm WHERE sm.PeriodKey = sb.PeriodKey))
                                 OR EXISTS (SELECT 1 FROM cfg.ApprovedBindingSetItem AS f JOIN @gt AS x ON x.TableDefId = f.TableDefId
                                             WHERE x.TableDefId IN (SELECT TableDefId FROM @gx) AND REPLACE(f.MatchJson, CHAR(32), N'') <> N'{}') THEN 1 ELSE 0 END;
        -- R4: the set of the row's sheet month, as in the _vN proc; a version without approval has none.
        SET @held = CASE WHEN EXISTS (SELECT 1 FROM @gt AS x JOIN cfg.SheetDef AS hsd ON hsd.Id = x.SheetDefId
                                        JOIN cfg.TemplateVersion AS htv ON htv.Id = hsd.TemplateVersionId
                                       WHERE x.TableDefId IN (SELECT TableDefId FROM @gx) AND htv.WorkflowMode <> 0)
                         THEN N'CASE WHEN ' + @wfCase + N' = 0 THEN ISNULL(a.ApprovedBindingSetId, 0) ELSE 0 END'
                         ELSE N'ISNULL(a.ApprovedBindingSetId, 0)' END;
        SET @stateJoin = CONCAT(N'
LEFT JOIN wf.ApprovalState AS a ON a.DocumentId = d.Id AND a.SheetDefId = ', @sheetCase,
N' AND a.PeriodKey = ti.PeriodKey
                               AND (a.SheetCopyId = ti.SheetCopyId OR (a.SheetCopyId IS NULL AND ti.SheetCopyId IS NULL))
LEFT JOIN rpt.fn_ArchivedMonths() AS am ON am.ProjectId = d.ProjectId AND am.PeriodKey = ti.PeriodKey');
        SET @ownerState = CONCAT(N'
                                                          LEFT JOIN wf.ApprovalState AS oa ON oa.DocumentId = oi.DocumentId AND oa.SheetDefId = ',
                                 REPLACE(@sheetCase, N'ti.TableDefId', N'oi.TableDefId'), N' AND oa.PeriodKey = oi.PeriodKey AND oa.SheetCopyId IS NULL');
        SET @rvRef = CASE WHEN @rvPred = 0 THEN N'r' ELSE N'rv' END;

        INSERT INTO @ci (ColId, Code, DataType, Fam, IsMonth, MonthNo, Ord, Routed, Rc, YearVersion)
        SELECT cd.Id, cd.Code, cd.DataType,
               CASE cd.DataType WHEN 0 THEN 0 WHEN 3 THEN 3 WHEN 4 THEN 4 WHEN 5 THEN 5 WHEN 7 THEN 7 ELSE 1 END,
               cd.IsMonthColumn, cd.MonthNumber,
               CAST(x.TemplateVersionId AS bigint) * 4294967296 + cd.Id,
               CASE WHEN x.LayoutKind = 0 THEN x.Routed ELSE 0 END, CASE WHEN x.LayoutKind = 0 THEN x.Rc ELSE 0 END, x.Rc
          FROM cfg.ColumnDef AS cd JOIN @gt AS x ON x.TableDefId = cd.TableDefId
         WHERE x.TableDefId IN (SELECT TableDefId FROM @gx) AND cd.IsDeleted = 0;
        INSERT INTO @cols (Code, FirstOrd) SELECT Code, MIN(Ord) FROM @ci GROUP BY Code ORDER BY MIN(Ord);
        -- ✎ PERF: ознаки коду набором (як раніше в циклі: тип / місяць / Rc - ОСТАННЯ версія коду, Ord унікальний; конфлікт -
        -- більше однієї родини зберігання; зайнятість імен <Код>_Text / <Код>_Id - є такий код у групі). RECOMPILE - реальна
        -- кількість рядків змінних-таблиць (хеш-зʼєднання замість вкладених циклів).
        UPDATE c SET LastType = l.DataType, LastIsMonth = l.IsMonth, LastMonthNo = l.MonthNo, LastRc = l.YearVersion, Conflict = l.Conflict
          FROM @cols AS c
          JOIN (SELECT Code, DataType, IsMonth, MonthNo, YearVersion,
                       ROW_NUMBER() OVER (PARTITION BY Code ORDER BY Ord DESC) AS Rn,
                       CASE WHEN MIN(Fam) OVER (PARTITION BY Code) <> MAX(Fam) OVER (PARTITION BY Code) THEN 1 ELSE 0 END AS Conflict
                  FROM @ci) AS l ON l.Code = c.Code AND l.Rn = 1
        OPTION (RECOMPILE);
        UPDATE c SET TextTaken = CASE WHEN EXISTS (SELECT 1 FROM @cols AS x WHERE x.Code = c.Code + N'_Text') THEN 1 ELSE 0 END,
                     IdTaken = CASE WHEN EXISTS (SELECT 1 FROM @cols AS x WHERE x.Code = c.Code + N'_Id') THEN 1 ELSE 0 END
          FROM @cols AS c
        OPTION (RECOMPILE);

        DELETE FROM @alias;
        INSERT INTO @alias (Scope, Code, Other)
        SELECT DISTINCT r.Scope, a.Code, b.Code FROM @sp AS r
          JOIN @ci AS a ON a.ColId = r.FromId JOIN @ci AS b ON b.ColId = r.ToId WHERE a.Code <> b.Code
        UNION
        SELECT DISTINCT r.Scope, b.Code, a.Code FROM @sp AS r
          JOIN @ci AS a ON a.ColId = r.FromId JOIN @ci AS b ON b.ColId = r.ToId WHERE a.Code <> b.Code;
        WHILE @@ROWCOUNT > 0
            INSERT INTO @alias (Scope, Code, Other)
            SELECT DISTINCT x.Scope, x.Code, y.Other FROM @alias AS x JOIN @alias AS y ON y.Scope = x.Scope AND y.Code = x.Other
             WHERE x.Code <> y.Other
               AND NOT EXISTS (SELECT 1 FROM @alias AS z WHERE z.Scope = x.Scope AND z.Code = x.Code AND z.Other = y.Other);

        -- B6 L8 (Audit-2 17.11): SQL Server allows 1024 columns per view. The yearly Land T9_07 with its <Code>_Text companions
        -- went over it -> 4505 on CREATE VIEW, which stopped the run (the stable view stayed stale). The _Text companions (type
        -- of the LATEST version of each code, as in the loop) now count towards the 1000-column check below -> 50422 at the end,
        -- the other groups are generated.
        -- B170 (human 18.11 ~00:35Z, quiz «У всіх річних», D-547): a MONTH Calculated/Formula column whose latest version is the
        -- year layout (Rc = 1, Layout = 1) NEVER gets a _Text companion; non-month companions stay, monthly layouts unchanged.
        -- ✎ PERF: ознаки останньої версії коду й зайнятість імені <Код>_Text - з @cols (раніше той самий підрахунок по @ci).
        SELECT @limText = COUNT(*) FROM @cols WHERE LastType IN (6, 8) AND NOT (LastIsMonth = 1 AND LastRc = 1) AND TextTaken = 0;

        -- ✎ PERF: Id коду з аліасами по скоупах - набором для всіх кодів (раніше три вставки в @cid на кожну колонку):
        -- скоуп 0 - Id самого коду і його аліасів скоупу 0; скоуп s - Id аліасів скоупу s, яких немає в скоупі 0.
        DELETE FROM @cidAll;
        INSERT INTO @cidAll (Seq, Scope, ColId)
        SELECT c.Seq, 0, i.ColId FROM @cols AS c JOIN @ci AS i ON i.Code = c.Code
        UNION
        SELECT c.Seq, 0, i.ColId FROM @cols AS c JOIN @alias AS a ON a.Scope = 0 AND a.Code = c.Code JOIN @ci AS i ON i.Code = a.Other
        OPTION (RECOMPILE);
        INSERT INTO @cidAll (Seq, Scope, ColId)
        SELECT DISTINCT c.Seq, a.Scope, i.ColId FROM @cols AS c JOIN @alias AS a ON a.Scope > 0 AND a.Code = c.Code JOIN @ci AS i ON i.Code = a.Other
         WHERE NOT EXISTS (SELECT 1 FROM @cidAll AS z WHERE z.Seq = c.Seq AND z.Scope = 0 AND z.ColId = i.ColId)
        OPTION (RECOMPILE);

        SET @seq = (SELECT MIN(Seq) FROM @cols);
        WHILE @seq IS NOT NULL
        BEGIN
            -- Type / month placement come from the LATEST version that has the code (@cols, набором вище).
            SELECT @colCode = Code, @colType = LastType, @isMonth = LastIsMonth, @monthNo = LastMonthNo, @lastRc = LastRc, @conflict = Conflict
              FROM @cols WHERE Seq = @seq;
            SET @n = @n + 1;
            -- ✎ PERF: фрагменти ЦІЄЇ колонки (рядок @acc наприкінці ітерації); групові значення склеюються після циклу.
            SELECT @select = N'', @selectText = N'', @selectRv = N'', @selectTextRv = N'', @plainAgg = N'', @plainAggS = N'', @scAggS = N'',
                   @famAgg = N'', @rvIds = N'', @rvAgg = N'', @rvPack = N'', @rvExprs = N'', @orvIds = N'', @orvPack = N'',
                   @orvExprs = N'', @rcSlots = N'', @conflictCodes = N'';
            DELETE FROM @cid;
            INSERT INTO @cid (Scope, ColId) SELECT Scope, ColId FROM @cidAll WHERE Seq = @seq;
            SET @ids = STUFF((SELECT N',' + CAST(ColId AS nvarchar(10)) FROM @cid WHERE Scope = 0 ORDER BY ColId
                              FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 1, N'');
            SET @allIds = STUFF((SELECT N',' + CAST(k.ColId AS nvarchar(10)) FROM (SELECT DISTINCT ColId FROM @cid) AS k ORDER BY k.ColId
                              FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 1, N'');
            -- B129: надлишок скоупів - " OR (#c# IN (..) AND sp.Sc = s)"; без нього текст як до B129. sp.Sc - скоуп рядка через
            -- похідну таблицю всередині apply: зовнішнє посилання (d.ProjectId) в агрегаті разом із колонкою x/q - помилка 8124.
            SET @extraTpl = COALESCE((SELECT N' OR (#c# IN (' + STUFF((SELECT N',' + CAST(e.ColId AS nvarchar(10)) FROM @cid AS e
                                                                       WHERE e.Scope = sc.Scope ORDER BY e.ColId
                                                                       FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 1, N'')
                                              + N') AND sp.Sc = ' + CAST(sc.Scope AS nvarchar(10)) + N')'
                                        FROM @scopes AS sc WHERE sc.Scope > 0 AND EXISTS (SELECT 1 FROM @cid AS e WHERE e.Scope = sc.Scope)
                                       ORDER BY sc.Scope FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N'');
            SET @inTpl = CASE WHEN @extraTpl = N'' THEN N'#c# IN (' + @ids + N')' ELSE N'(#c# IN (' + @ids + N')' + @extraTpl + N')' END;
            SET @predTpl = CASE WHEN @extraTpl <> N'' THEN @inTpl
                                WHEN CHARINDEX(N',', @ids) > 0 THEN N'#c# IN (' + @ids + N')' ELSE N'#c# = ' + @ids END;
            SET @pred = REPLACE(@predTpl, N'#c#', N'x.ColumnDefId');
            IF @extraTpl <> N''
                SET @anyExtra = 1;
            SET @raw1 = CASE @colType WHEN 0 THEN N'ValueString' WHEN 3 THEN N'ValueBool' WHEN 4 THEN N'ValueDate'
                                      WHEN 5 THEN N'ValueRegistryEntryId' WHEN 7 THEN N'ValueUnitId' ELSE N'ValueNumeric' END;
            SET @numRef = N'pc.v' + CAST(@n AS nvarchar(10));
            SET @strRef = N'pc.s' + CAST(@n AS nvarchar(10));
            -- ✎ L5: обчислювана колонка маршрутизується, якщо її Id є у версії з Layout = 1 (Rc).
            SET @routed = CASE WHEN @routedGroup = 1 AND @conflict = 0
                                    AND (@colType NOT IN (6, 8)
                                         OR (@colType IN (6, 8) AND EXISTS (SELECT 1 FROM @cid AS k JOIN @ci AS c ON c.ColId = k.ColId WHERE c.Rc = 1)))
                                    AND (@isMonth = 0 OR @monthNo BETWEEN 1 AND 12) THEN 1 ELSE 0 END;
            -- fx-one-cell-two-numbers: an ENTERED column of a year layout - the owner's number, see the _vN procedure.
            SET @rcIn = CASE WHEN @routed = 1 AND @colType NOT IN (6, 8)
                                  AND EXISTS (SELECT 1 FROM @cid AS k JOIN @ci AS c ON c.ColId = k.ColId WHERE c.Rc = 1) THEN 1 ELSE 0 END;
            SET @rcCol = CASE WHEN @routed = 1 AND @colType IN (6, 8) THEN 1 ELSE 0 END;
            -- Q-17.slotmap: кожен Id коду (з аліасами) - рядок мапи у слоті @n; Mo - лише для маршрутизованої колонки
            -- (D-474: і лише для Id маршрутизованої версії - Id немаршрутизованої читаються як власна копія, pc).
            -- ✎ L5: для обчислюваної - лише Id версій з Layout = 1 (Rc), прапор їх не маршрутизує.
            INSERT INTO @slot (ColumnDefId, Slot, Mo, Scope)
            SELECT c.ColId, @n, CASE WHEN @routed = 1 AND CASE WHEN @rcCol = 1 THEN c.Rc ELSE c.Routed END = 1
                                     THEN CASE WHEN @isMonth = 1 THEN @monthNo ELSE 0 END END, k.Scope
              FROM @cid AS k JOIN @ci AS c ON c.ColId = k.ColId;
            SET @slotAgg = CASE WHEN @colType = 3
                                THEN N'MAX(CAST(CASE WHEN m.Slot = ' + CAST(@n AS nvarchar(10)) + N' THEN x.' + @raw1 + N' END AS tinyint))'
                                ELSE N'MAX(CASE WHEN m.Slot = ' + CAST(@n AS nvarchar(10)) + N' THEN x.' + @raw1 + N' END)' END;

            IF @conflict = 1
            BEGIN
                -- Type conflict across versions: every value as text, one aggregate per storage family.
                SET @conflictCodes = N', ' + @colCode;   -- ✎ PERF: роздільник перед кожним; перший знімає STUFF після циклу
                SET @agg = STUFF((SELECT N', MAX(CASE WHEN x.ColumnDefId IN (' + f.Ids + N') THEN '
                                    + CASE f.Fam WHEN 0 THEN N'x.ValueString'
                                                 WHEN 3 THEN N'CASE WHEN x.ValueBool = 1 THEN N''1'' WHEN x.ValueBool = 0 THEN N''0'' END'
                                                 WHEN 4 THEN N'CONVERT(nvarchar(30), x.ValueDate, 126)'
                                                 WHEN 5 THEN N'CONVERT(nvarchar(20), x.ValueRegistryEntryId)'
                                                 WHEN 7 THEN N'CONVERT(nvarchar(20), x.ValueUnitId)'
                                                 ELSE N'CONVERT(nvarchar(64), x.ValueNumeric)' END + N' END)'
                                    FROM (SELECT c1.Fam,
                                                 STUFF((SELECT N',' + CAST(c2.ColId AS nvarchar(10)) FROM @ci AS c2
                                                         WHERE c2.Code = c1.Code AND c2.Fam = c1.Fam ORDER BY c2.ColId
                                                           FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 1, N'') AS Ids
                                            FROM @ci AS c1 WHERE c1.Code = @colCode GROUP BY c1.Code, c1.Fam) AS f
                                   ORDER BY f.Fam FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 2, N'');
                SET @plainAgg = @plainAgg + N', COALESCE(' + @agg + N') AS v' + CAST(@n AS nvarchar(10));
                -- Q-17.slotmap: конфлікт типів - ті самі IN-списки (комірки його Id у потоці pc є: вони в мапі слота @n).
                SET @plainAggS = @plainAggS + N', COALESCE(' + @agg + N') AS v' + CAST(@n AS nvarchar(10));
                SET @plainCnt = @plainCnt + 1;
                SET @valueCol = @numRef;
                SET @colType = 0;   -- no companion, no methodology overlay
            END
            ELSE IF @routed = 0
            BEGIN
                -- One shared apply pc reads every non-routed column of the row by the cell key (PeriodKey, TableRowId); the cell key
                -- is unique, so MAX(CASE ..) is the value itself. bit is read as tinyint and returned as CAST(.. AS bit).
                SET @plainAgg = @plainAgg + N', '
                    + CASE WHEN @colType = 3
                           THEN N'MAX(CAST(CASE WHEN ' + @pred + N' THEN x.' + @raw1 + N' END AS tinyint))'
                           ELSE N'MAX(CASE WHEN ' + @pred + N' THEN x.' + @raw1 + N' END)' END
                    + N' AS v' + CAST(@n AS nvarchar(10));
                IF @colType IN (6, 8)
                    SET @plainAgg = @plainAgg + N', MAX(CASE WHEN ' + @pred + N' THEN x.ValueString END) AS s' + CAST(@n AS nvarchar(10));
                SET @plainAggS = @plainAggS + N', ' + @slotAgg + N' AS v' + CAST(@n AS nvarchar(10))
                    + CASE WHEN @colType IN (6, 8)
                           THEN N', MAX(CASE WHEN m.Slot = ' + CAST(@n AS nvarchar(10)) + N' THEN x.ValueString END) AS s' + CAST(@n AS nvarchar(10))
                           ELSE N'' END;
                SET @plainCnt = @plainCnt + 1;
                SET @valueCol = CASE WHEN @colType = 3 THEN N'CAST(' + @numRef + N' AS bit)' ELSE @numRef END;
            END
            ELSE
            BEGIN
                -- Month-routed (Q-17) input column: own computed cell (sc) > owner family value (fam) > own copy (sv); in a year layout only the owner's (fam).
                SET @aggBody = CASE WHEN @colType = 3
                                THEN N'MAX(CAST(CASE WHEN ' + @pred + N' THEN x.' + @raw1 + N' END AS tinyint))'
                                ELSE N'MAX(CASE WHEN ' + @pred + N' THEN x.' + @raw1 + N' END)' END;
                SET @agg = @aggBody + N' AS v' + CAST(@n AS nvarchar(10));
                IF @isMonth = 1
                    SET @monthMask = 1;
                ELSE
                    SET @needAnchor = 1;
                -- Q-17.perf3: own copy - the shared apply pc (same rows, same aggregate), not a second apply sv.
                -- ✎ L5: a routed computed column also carries its string result s<n> (the _Text companion), in pc and in fam.
                SET @plainAgg = @plainAgg + N', ' + @agg
                    + CASE WHEN @rcCol = 1 THEN N', MAX(CASE WHEN ' + @pred + N' THEN x.ValueString END) AS s' + CAST(@n AS nvarchar(10)) ELSE N'' END;
                -- Q-17.slotmap: pc and sc aggregate by slot (m.Slot) over the cells joined to the view's slot map.
                SET @plainAggS = @plainAggS + N', ' + @slotAgg + N' AS v' + CAST(@n AS nvarchar(10))
                    + CASE WHEN @rcCol = 1 THEN N', MAX(CASE WHEN m.Slot = ' + CAST(@n AS nvarchar(10)) + N' THEN x.ValueString END) AS s'
                                                + CAST(@n AS nvarchar(10)) ELSE N'' END;
                -- ✎ L5: a routed computed column has no sc layer (its own copy is shadowed, as in the API), and sc does not scan its slot.
                -- area-f-owner-month-once: nor has an entered one when every version of the group that has it is a year sheet.
                SET @noSc = CASE WHEN @rcIn = 1 AND NOT EXISTS (SELECT 1 FROM @cid AS k JOIN @ci AS c ON c.ColId = k.ColId WHERE c.Rc = 0) THEN 1 ELSE 0 END;
                IF @rcCol = 1
                    SET @rcSlots = @rcSlots + N',' + CAST(@n AS nvarchar(10));
                ELSE IF @noSc = 0
                    SET @scAggS = @scAggS + N', ' + @slotAgg + N' AS cv' + CAST(@n AS nvarchar(10));
                SET @plainCnt = @plainCnt + 1;
                -- Q-17.perf3: fam aggregates by slot (fm.Slot) over the OWNED cells only (map rows with Mo, rpt.ViewSlot), see the _vN proc.
                SET @famAgg = @famAgg + N', ' + CASE WHEN @colType = 3
                    THEN N'MAX(CAST(CASE WHEN fm.Slot = ' + CAST(@n AS nvarchar(10)) + N' THEN c.' + @raw1 + N' END AS tinyint))'
                    ELSE N'MAX(CASE WHEN fm.Slot = ' + CAST(@n AS nvarchar(10)) + N' THEN c.' + @raw1 + N' END)' END
                    + N' AS v' + CAST(@n AS nvarchar(10))
                    + CASE WHEN @rcCol = 1 THEN N', MAX(CASE WHEN fm.Slot = ' + CAST(@n AS nvarchar(10)) + N' THEN c.ValueString END) AS s'
                                                + CAST(@n AS nvarchar(10)) ELSE N'' END;
                IF @rcCol = 1
                BEGIN
                    -- ✎ L5: the owner's value with no own-copy fallback (shadowed); a non-monthly project, a sheet copy and (mixed
                    -- group) a row of a version without Layout = 1 read their own copy.
                    SET @valueCol = N'CASE WHEN ' + @owner + N' THEN fam.v' + CAST(@n AS nvarchar(10)) + N' ELSE pc.v' + CAST(@n AS nvarchar(10)) + N' END';
                    SET @numRef = @valueCol;
                    SET @strRef = N'CASE WHEN ' + @owner + N' THEN fam.s' + CAST(@n AS nvarchar(10)) + N' ELSE pc.s' + CAST(@n AS nvarchar(10)) + N' END';
                END
                ELSE
                BEGIN
                    SET @valueCol = N'COALESCE(sc.cv' + CAST(@n AS nvarchar(10)) + N', fam.v' + CAST(@n AS nvarchar(10)) + N', pc.v' + CAST(@n AS nvarchar(10)) + N')';
                    IF @rcIn = 1
                        SET @valueCol = N'CASE WHEN ' + @owner + N' THEN fam.v' + CAST(@n AS nvarchar(10)) + N' ELSE '
                                      + CASE WHEN @noSc = 0 THEN @valueCol ELSE N'pc.v' + CAST(@n AS nvarchar(10)) END + N' END';
                    IF @colType = 3
                        SET @valueCol = N'CAST(' + @valueCol + N' AS bit)';
                END
            END

            -- Calculated (8): the methodology result (as in the API slice and _vN), materialised value as the fallback.
            SET @valueColRv = @valueCol;
            IF @colType = 8
            BEGIN
                SET @valueColRv = N'COALESCE(' + @rvRef + N'.rv' + CAST(@n AS nvarchar(10)) + N', ' + @valueCol + N')';
                SET @rvIds = @rvIds + N', ' + @allIds;
                SET @rvAgg = @rvAgg + N', CAST(NULLIF(SUBSTRING(MAX(CASE WHEN ' + REPLACE(@inTpl, N'#c#', N'q.ColumnDefId')
                           + N' THEN q.Pack END), 11, 60), ''N'') AS decimal(34, 16)) AS rv' + CAST(@n AS nvarchar(10));
                SET @rvPack = @rvPack + N', MAX(CASE WHEN ' + REPLACE(@inTpl, N'#c#', N'q.ColumnDefId') + N' THEN q.Pack END) AS p' + CAST(@n AS nvarchar(10));
                SET @rvExprs = @rvExprs + N', CASE WHEN SUBSTRING(rvx.p' + CAST(@n AS nvarchar(10)) + N', 5, 1) = 0x01 THEN CAST(SUBSTRING(rvx.p'
                             + CAST(@n AS nvarchar(10)) + N', 6, 20) AS decimal(34, 16)) END AS rv' + CAST(@n AS nvarchar(10));
                -- ✎ L5b: a routed Calculated column (year layout) - the number of the OWNER period's Current run (orv below), fallback the owner's
                -- materialised value; rows without routing - the own period's run (rv) and the own copy, as before.
                IF @rcCol = 1
                BEGIN
                    SET @valueColRv = N'CASE WHEN ' + @owner + N' THEN COALESCE(orv.rv' + CAST(@n AS nvarchar(10)) + N', fam.v' + CAST(@n AS nvarchar(10))
                                    + N') ELSE COALESCE(' + @rvRef + N'.rv' + CAST(@n AS nvarchar(10)) + N', pc.v' + CAST(@n AS nvarchar(10)) + N') END';
                    SET @orvIds = @orvIds + N', ' + @allIds;
                    SET @orvPack = @orvPack + N', MAX(CASE WHEN q.Slot = ' + CAST(@n AS nvarchar(10)) + N' THEN q.Pack END) AS p' + CAST(@n AS nvarchar(10));
                    SET @orvExprs = @orvExprs + N', CASE WHEN SUBSTRING(k.p' + CAST(@n AS nvarchar(10)) + N', 5, 1) = 0x01 THEN CAST(SUBSTRING(k.p'
                                  + CAST(@n AS nvarchar(10)) + N', 6, 20) AS decimal(34, 16)) END AS rv' + CAST(@n AS nvarchar(10));
                END
            END

            SET @select = @select + N',
       ' + @valueCol + N' AS ' + QUOTENAME(@colCode);
            SET @hasText = CASE WHEN @colType IN (6, 8) AND NOT (@isMonth = 1 AND @lastRc = 1)
                                     AND (SELECT TextTaken FROM @cols WHERE Seq = @seq) = 0 THEN 1 ELSE 0 END;
            IF @hasText = 1
            BEGIN
                SET @selectText = @selectText + N',
       CASE WHEN ' + @numRef + N' IS NULL THEN ' + @strRef + N' END AS ' + QUOTENAME(@colCode + N'_Text');
                SET @selectTextRv = @selectTextRv + N',
       CASE WHEN ' + CASE WHEN @colType = 8 AND @rcCol = 1 THEN @valueColRv   -- ✎ L5b: the owner's final number
                          WHEN @colType = 8 THEN N'COALESCE(' + @rvRef + N'.rv' + CAST(@n AS nvarchar(10)) + N', ' + @numRef + N')' ELSE @numRef END
                                + N' IS NULL THEN ' + @strRef + N' END AS ' + QUOTENAME(@colCode + N'_Text');
            END
            SET @selectRv = @selectRv + N',
       ' + @valueColRv + N' AS ' + QUOTENAME(@colCode);
            -- PERMUSE: a Lookup column also exposes its record id under the explicit name <Code>_Id (the id is what SSRS joins on:
            -- permit id, NAE id, substance id). <Code> itself is unchanged (the same id), so existing reports keep working and the
            -- join key keeps its name if <Code> ever becomes the readable value. Skipped when the template already has a <Code>_Id
            -- column or the column is a type-conflict nvarchar column (@colType was reset to 0 above).
            SET @hasId = CASE WHEN @colType = 5 AND (SELECT IdTaken FROM @cols WHERE Seq = @seq) = 0 THEN 1 ELSE 0 END;
            IF @hasId = 1
            BEGIN
                SET @selectText = @selectText + N',
       ' + @valueCol + N' AS ' + QUOTENAME(@colCode + N'_Id');
                SET @selectTextRv = @selectTextRv + N',
       ' + @valueColRv + N' AS ' + QUOTENAME(@colCode + N'_Id');
                SET @extra = @extra + 1;
            END
            -- N .. HasId: what rpt.fn_ViewRowBytes and rpt.fn_ViewBlockLists need of the column (@conflict - text made of several numbers or types).
            INSERT INTO @acc (Seq, N, Raw1, IsNum, HasText, Typed, HasId, Sel, SelText, SelRv, SelTextRv, PlainAgg, PlainAggS, ScAggS, FamAgg, RvIds, RvAgg, RvPack, RvExprs,
                              OrvIds, OrvPack, OrvExprs, RcSlots, ConflictCodes)
            VALUES (@seq, @n, CASE WHEN @conflict = 1 THEN N'' ELSE @raw1 END, CASE WHEN @conflict = 0 AND @raw1 = N'ValueNumeric' THEN 1 ELSE 0 END,
                    @hasText, 0, @hasId, @select, @selectText, @selectRv, @selectTextRv, @plainAgg, @plainAggS, @scAggS, @famAgg, @rvIds, @rvAgg, @rvPack,
                    @rvExprs, @orvIds, @orvPack, @orvExprs, @rcSlots, @conflictCodes);
            SET @seq = (SELECT TOP (1) Seq FROM @cols WHERE Seq > @seq ORDER BY Seq);   -- ✎ PERF: TOP (1) - пошук першого, не діапазон до кінця
        END
        -- rpt-wide-view-row-size: does the row fit; if not, the numbers go in blocks (below, once the lists are joined). Slot @n = the order of @acc.
        -- One text for the whole view: made for every column by itself it cost a third of the loop above (template of 86 tables: 20 s of 60).
        SET @vc = COALESCE((SELECT a.N AS n, a.Raw1 AS w, a.IsNum AS u, CAST(CASE WHEN a.FamAgg <> N'' THEN 1 ELSE 0 END AS bit) AS f,
                                   CAST(CASE WHEN a.ScAggS <> N'' THEN 1 ELSE 0 END AS bit) AS c, a.HasText AS s, a.Typed AS t,
                                   CAST(CASE WHEN a.RvAgg <> N'' THEN 1 ELSE 0 END AS bit) AS r, CAST(CASE WHEN a.OrvPack <> N'' THEN 1 ELSE 0 END AS bit) AS o,
                                   a.HasId AS i, CASE WHEN a.IsNum = 0 THEN a.FamAgg END AS fa, CASE WHEN a.IsNum = 0 THEN a.PlainAggS END AS pa,
                                   CASE WHEN a.IsNum = 0 THEN a.ScAggS END AS ca, a.RvAgg AS ra
                              FROM @acc AS a ORDER BY a.Seq FOR JSON PATH), N'[]');
        DECLARE @no TABLE (Seq int NOT NULL PRIMARY KEY, N int NOT NULL);
        DELETE FROM @no;
        INSERT INTO @no (Seq, N)
        SELECT a.Seq, a.N FROM @acc AS a WHERE a.IsNum = 1;
        DECLARE @rowBytes int = 0, @outBytes int = 0, @fit int = 8060, @outFit int = 6600;
        SELECT @rowBytes = w.Bytes, @outBytes = w.OutBytes, @fit = w.Limit, @outFit = w.OutLimit FROM rpt.fn_ViewRowBytes(@vc) AS w;
        IF @rowBytes > @fit AND EXISTS (SELECT 1 FROM @no)
        BEGIN
            SELECT @blk = 1, @rowBytes = w.BlockBytes, @size = w.BlockSize FROM rpt.fn_ViewRowBytes(@vc) AS w;
            UPDATE a SET Sel = rpt.fn_ViewBlockRefs(a.Sel, k.N, @size), SelText = rpt.fn_ViewBlockRefs(a.SelText, k.N, @size),
                         SelRv = rpt.fn_ViewBlockRefs(a.SelRv, k.N, @size), SelTextRv = rpt.fn_ViewBlockRefs(a.SelTextRv, k.N, @size)
              FROM @acc AS a JOIN @no AS k ON k.Seq = a.Seq;
        END
        IF @rowBytes > @fit
            SET @tight = CONCAT(N'row too wide: ', @header, N': ', @rowBytes, N' bytes, the limit is ', @fit);
        -- F60: as in the _vN proc; a name is asked for as soon as one version of the group brought it later than another.
        DELETE FROM @late;
        INSERT INTO @late (Seq, Ids)
        SELECT c.Seq, STUFF((SELECT CONCAT(N', ', i.ColId) AS [text()] FROM @ci AS i WHERE i.Code = c.Code ORDER BY i.ColId
                               FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 2, N'')
          FROM @cols AS c
         WHERE c.Code IN (SELECT n.Code FROM @gx AS x JOIN @added AS n ON n.TableDefId = x.TableDefId);
        SET @lateJoin = N'';
        IF EXISTS (SELECT 1 FROM @late)
        BEGIN
            UPDATE a SET Sel = rpt.fn_LateColumnSql(a.Sel, k.Mark), SelText = rpt.fn_LateColumnSql(a.SelText, k.Mark),
                         SelRv = rpt.fn_LateColumnSql(a.SelRv, k.Mark), SelTextRv = rpt.fn_LateColumnSql(a.SelTextRv, k.Mark)
              FROM @acc AS a JOIN (SELECT l.Seq, CONCAT(N'ltc.c', l.Seq) AS Mark FROM @late AS l) AS k ON k.Seq = a.Seq;
            SET @lateJoin = CONCAT(CAST(N'' AS nvarchar(max)), N'
LEFT JOIN (SELECT l.ApprovalStateId', (SELECT CONCAT(N', MAX(CASE WHEN l.ColumnDefId IN (', x.Ids, N') THEN 1 END) AS c', x.Seq) AS [text()]
                                         FROM @late AS x ORDER BY x.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N'
             FROM rpt.fn_LateColumns() AS l
            WHERE l.ColumnDefId IN (', STUFF((SELECT CONCAT(N', ', x.Ids) AS [text()] FROM @late AS x ORDER BY x.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 2, N''), N')
            GROUP BY l.ApprovalStateId) AS ltc ON ltc.ApprovalStateId = a.Id');
        END
        -- ✎ PERF: склеювання фрагментів колонок - один прохід на кожен текст (за Seq). Порожня група - N'' (як ініціалізація вище).
        SELECT @select = COALESCE((SELECT a.Sel AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @selectText = COALESCE((SELECT a.SelText AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @selectRv = COALESCE((SELECT a.SelRv AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @selectTextRv = COALESCE((SELECT a.SelTextRv AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @plainAgg = COALESCE((SELECT a.PlainAgg AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @plainAggS = COALESCE((SELECT a.PlainAggS AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @scAggS = COALESCE((SELECT a.ScAggS AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @famAgg = COALESCE((SELECT a.FamAgg AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @rvIds = COALESCE((SELECT a.RvIds AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @rvAgg = COALESCE((SELECT a.RvAgg AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @rvPack = COALESCE((SELECT a.RvPack AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @rvExprs = COALESCE((SELECT a.RvExprs AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @orvIds = COALESCE((SELECT a.OrvIds AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @orvPack = COALESCE((SELECT a.OrvPack AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @orvExprs = COALESCE((SELECT a.OrvExprs AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @rcSlots = COALESCE((SELECT a.RcSlots AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @conflictCodes = COALESCE(STUFF((SELECT a.ConflictCodes AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 2, N''), N'');
        SET @select = @select + @selectText;
        SET @selectRv = @selectRv + @selectTextRv;
        IF @blk = 1
        BEGIN
            SELECT @famAgg = CASE WHEN @famAgg = N'' THEN N'' ELSE b.FamIn END, @plainAggS = b.PcIn, @scAggS = CASE WHEN @scAggS = N'' THEN N'' ELSE b.ScIn END,
                   @rvPack = CASE WHEN @rvPack = N'' THEN N'' ELSE b.RvIn END, @rvExprs = b.RvRow, @rvAgg = COALESCE(b.RvOne, N''),
                   @orvPack = CASE WHEN @orvPack = N'' THEN N'' ELSE b.OrvIn END, @orvExprs = b.OrvOut,
                   @famHead = N'SELECT k.ProjectId, k.DocumentId, k.Yr, k.RowKey' + b.FamOut + N' FROM (',
                   @famTail = N', (fm.Slot - 1) / ' + CAST(@size AS nvarchar(3)) + N') AS k GROUP BY k.ProjectId, k.DocumentId, k.Yr, k.RowKey',
                   @pcHead = N'SELECT ' + STUFF(b.PcOut, 1, 2, N'') + N' FROM (', @pcTail = N' GROUP BY (m.Slot - 1) / ' + CAST(@size AS nvarchar(3)) + N') AS k',
                   @scHead = N'SELECT ' + STUFF(b.ScOut, 1, 2, N'') + N' FROM (',
                   @rvHead = N'SELECT k.SourceRowKey' + b.RvOut + N' FROM (', @rvTail = N', (vm.Slot - 1) / ' + CAST(@size AS nvarchar(3)) + N') AS k GROUP BY k.SourceRowKey',
                   @orvTail = N', (q.Slot - 1) / ' + CAST(@size AS nvarchar(3)), @orvEnd = N' GROUP BY k.ProjectId, k.DocumentId, k.Yr, k.SourceRowKey', @blk = 1
              FROM rpt.fn_ViewBlockLists(@vc, @size) AS b;
        END

        -- B6 L8: the _Text companions count too (they were not counted, and 4505 stopped the run instead of 50422).
        SET @extra = @extra + @limText;
        IF @n + @extra > 1000
        BEGIN
            SET @failure = COALESCE(@failure, CONCAT(N'rpt.usp_GenerateStableViews: ', @header, N' has ', @n + @extra,
                                  N' columns, the view holds at most 1000.'));
            GOTO next_group;
        END

        -- Q-17.slotmap: a group with month-routed columns reads the slot map rpt.ViewSlot (pc, sc, fam); the others are unchanged.
        -- AN-163: so does a group whose code maps to SEVERAL ColumnDefIds (several versions or aliases): with IN (<ids>) per
        -- aggregate every cell paid ~N comparisons x ~260 aggregates (Land T3_00, 9 versions: pc 3,5 s CPU of 8 s for 5 518 rows);
        -- by slot it is one seek of the map and one int comparison per aggregate. Values are the same (the map holds every id of
        -- the code in its slot; a type-conflict code keeps its IN lists, they are inside @plainAggS too). Requires @MonthRouting
        -- (the OFF text stays as it was).
        SET @useSlots = CASE WHEN @monthMask <> 0 OR @needAnchor = 1 OR @blk = 1 THEN 1
                             WHEN @MonthRouting = 1 AND (SELECT COUNT(*) FROM @slot) > @n THEN 1 ELSE 0 END;
        -- B129: рядки мапи скоупу s - лише для проєктів скоупу s (скоуп рядка - вираз за проєктом); без них текст як до B129.
        SET @scopeD = N'';
        SET @scopeC = N'';
        SET @spJoin = CASE WHEN @anyExtra = 1 OR EXISTS (SELECT 1 FROM @slot WHERE Scope > 0)
                           THEN N' CROSS JOIN (SELECT ' + @scExpr + N' AS Sc) AS sp' ELSE N'' END;
        IF EXISTS (SELECT 1 FROM @slot WHERE Scope > 0)
        BEGIN
            SET @scopeC = N' AND fm.Scope IN (0, c.Sc)';
            SET @scopeD = N' AND m.Scope IN (0, sp.Sc)';
        END
        IF @blk = 1
            -- HASH: the numbers of an instance look their blocks up in one reading of the map; a seek for each number read the map 11 520 times
            -- where there are 96 instances of 120 numbers (ReportViewLandShapeTests).
            SET @rvSlot = N'
                  INNER HASH JOIN rpt.ViewSlot AS vm ON vm.ViewName = ' + @vnLit + N' AND vm.ColumnDefId = q.ColumnDefId' + REPLACE(@scopeD, N' m.', N' vm.');
        IF @plainCnt > 0
            SET @joins = @joins + CASE WHEN @useSlots = 1 THEN N'
OUTER APPLY (' + @pcHead + N'SELECT ' + STUFF(@plainAggS, 1, 2, N'') + N' FROM doc.CellValue AS x WITH (FORCESEEK (1 (PeriodKey, TableRowId)))' + @spJoin + N' INNER LOOP JOIN rpt.ViewSlot AS m ON m.ViewName = ' + @vnLit
                + N' AND m.ColumnDefId = x.ColumnDefId' + @scopeD + N' WHERE x.PeriodKey = r.PeriodKey AND x.TableRowId = r.Id' + @pcTail + N') AS pc' ELSE N'
OUTER APPLY (SELECT ' + STUFF(@plainAgg, 1, 2, N'') + N' FROM doc.CellValue AS x WITH (FORCESEEK (1 (PeriodKey, TableRowId)))' + @spJoin + N' WHERE x.PeriodKey = r.PeriodKey AND x.TableRowId = r.Id) AS pc' END;

        IF @monthMask <> 0 OR @needAnchor = 1
        BEGIN
            -- Owner values (monthly: instance of the column month; entered non-monthly: year anchor) are collected ONCE per
            -- (document, year, RowKey) by one set-based pass, as in the _vN views (Q-17.perf2), over the OWNED cells only (Q-17.perf3):
            -- the owner map is the view's rpt.ViewSlot rows with Mo (Q-17.slotmap; was an inline VALUES list of every id x slot).
            SET @ownerRows = N'
LEFT HASH JOIN (' + @famHead + N'SELECT c.ProjectId, c.DocumentId, c.Yr, c.RowKey' + @famAgg + N'
                  FROM rpt.ViewSlot AS fm
                  INNER HASH JOIN (SELECT od.ProjectId, oi.DocumentId, oi.PeriodKey / 100 AS Yr, oi.PeriodKey, pa.AnchorKey, ow.RowKey, x.ColumnDefId,
                                          x.ValueString, x.ValueNumeric, x.ValueDate, x.ValueBool, x.ValueRegistryEntryId, x.ValueUnitId'
                    + CASE WHEN @scopeC = N'' THEN N'' ELSE N', COALESCE(vps.Scope, 0) AS Sc' END + N'
                                     FROM doc.TableInstance AS oi
                                     JOIN doc.Document AS od ON od.Id = oi.DocumentId'
                    + CASE WHEN @scopeC = N'' THEN N'' ELSE N'
                                     LEFT JOIN rpt.ViewProjectScope AS vps ON vps.TemplateId = ' + CAST(COALESCE(@tid, 0) AS nvarchar(10))
                                     + N' AND vps.ProjectId = od.ProjectId' END + N'
                                     LEFT JOIN (SELECT ProjectId, PeriodKey / 100 AS Yr, MIN(PeriodKey) AS AnchorKey
                                                  FROM doc.Period GROUP BY ProjectId, PeriodKey / 100) AS pa
                                            ON pa.ProjectId = od.ProjectId AND pa.Yr = oi.PeriodKey / 100
                                     JOIN doc.TableRow AS ow WITH (FORCESEEK) ON ow.PeriodKey = oi.PeriodKey AND ow.TableInstanceId = oi.Id AND ow.IsDeleted = 0
                                     JOIN doc.CellValue AS x WITH (FORCESEEK (1 (PeriodKey, TableRowId))) ON x.PeriodKey = ow.PeriodKey AND x.TableRowId = ow.Id
                                    WHERE oi.TableDefId IN (' + @tids + N')'
                    -- ✎ L5: with routed computed columns the owner is the sheet ORIGINAL only (API: OriginalOnly); otherwise as before.
                    -- fx-one-cell-two-numbers: the same for a year layout with entered columns only (@rcTids: tables of such versions).
                    + CASE WHEN @rcSlots <> N'' OR @rcTids IS NOT NULL THEN N' AND oi.SheetCopyId IS NULL' ELSE N'' END + N') AS c
                          ON c.ColumnDefId = fm.ColumnDefId
                         AND ((fm.Mo > 0 AND c.PeriodKey % 100 = fm.Mo) OR (fm.Mo = 0 AND c.PeriodKey = c.AnchorKey))' + @scopeC + N'
                 WHERE fm.ViewName = ' + @vnLit + N' AND fm.Mo IS NOT NULL
                 GROUP BY c.ProjectId, c.DocumentId, c.Yr, c.RowKey' + @famTail + N') AS fam
       ON p.PeriodKind = 0 AND fam.ProjectId = d.ProjectId AND fam.DocumentId = ti.DocumentId AND fam.Yr = ti.PeriodKey / 100 AND fam.RowKey = r.RowKey' + @mixedGuard;
            -- Own computed cell (sc): only the computed cells of ROUTED columns (map rows with Mo) reach the aggregate.
            -- ✎ L5: not the slots of routed computed columns; no routed input column at all - no sc (STUFF(N'') is NULL).
            SET @ownerCells = N'';
            IF @scAggS <> N''
                SET @ownerCells = N'
OUTER APPLY (' + @scHead + N'SELECT ' + STUFF(@scAggS, 1, 2, N'') + N' FROM doc.CellValue AS x WITH (FORCESEEK (1 (PeriodKey, TableRowId)))' + @spJoin + N' INNER LOOP JOIN rpt.ViewSlot AS m ON m.ViewName = ' + @vnLit
                    + N' AND m.ColumnDefId = x.ColumnDefId AND m.Mo IS NOT NULL'
                    + CASE WHEN @rcSlots <> N'' THEN N' AND m.Slot NOT IN (' + STUFF(@rcSlots, 1, 1, N'') + N')' ELSE N'' END
                    + @scopeD + N' WHERE x.PeriodKey = r.PeriodKey AND x.TableRowId = r.Id AND x.IsCalculated = 1' + @pcTail + N') AS sc';
            SET @joins = @ownerRows + @joins + @ownerCells;
        END

        -- Methodology results for Calculated columns: same set-based read as _vN (Q-17.recalc / perf / rvshape).
        -- AN-163: only the bindings of the ROW's own version (bb.TableDefId = ti.TableDefId), as the API slice
        -- (CalculatedCellOverlay: b.TableDefId == table.TableDefId) and the row's _vN view do. Bindings of every version of the
        -- group joined the same results once per version (Land T3_00, 9 versions: 88 032 results -> 704 256 rows, rv 4,5 s
        -- CPU of 8 s) and let a binding of another version fill a row its own version does not bind.
        -- The versions of the methodologies: read once from ten columns on, as in rpt.usp_GenerateTemplateViews.
        IF @rvIds <> N'' AND @rvPred = 0
        BEGIN
            SET @rowApply = N'
CROSS APPLY (SELECT r0.Id, r0.RowKey, r0.Ordinal, r0.PeriodKey' + @rvExprs + N'
             FROM doc.TableRow AS r0
             LEFT HASH JOIN (' + @rvHead + N'SELECT q.SourceRowKey' + @rvPack + N'
                  FROM (SELECT t.SourceRowKey, t.ColumnDefId,
                               CAST(t.BindingId AS binary(4)) + CAST(CASE WHEN t.Total IS NULL THEN 0 ELSE 1 END AS binary(1))
                               + CAST(COALESCE(t.Total, 0) AS binary(20)) AS Pack
                        FROM (SELECT g.SourceRowKey, g.BindingId, g.ColumnDefId,
                                     CASE WHEN MAX(g.Own) = 1
                                          THEN CASE WHEN MAX(CASE WHEN g.Own = 1 THEN g.Amb END) = 1 THEN NULL ELSE SUM(CASE WHEN g.Own = 1 THEN g.SubTotal END) END
                                          ELSE CASE WHEN MAX(CASE WHEN g.Own = 0 THEN g.Amb END) = 1 THEN NULL ELSE SUM(CASE WHEN g.Own = 0 THEN g.SubTotal END) END
                                     END AS Total
                              FROM (SELECT u.SourceRowKey, u.BindingId, u.ColumnDefId, u.Own, MIN(u.Value) AS SubTotal,
                                           CASE WHEN MIN(u.Value) <> MAX(u.Value) OR MIN(u.UnitId) <> MAX(u.UnitId) THEN 1 ELSE 0 END AS Amb
                                    FROM (SELECT cr.SourceRowKey, b.Id AS BindingId, b.ColumnDefId, cr.SubstanceEntryId, cr.Value, cr.UnitId,
                                                 CASE WHEN cr.TableInstanceId IS NULL THEN 0 ELSE 1 END AS Own
                                          FROM {RUN} AS ru
                                          INNER LOOP JOIN {CR} AS cr ON cr.PeriodKey = ti.PeriodKey AND cr.DocumentId = d.Id AND cr.CalculationRunId = ru.Id
                                          INNER HASH JOIN (SELECT bb.Id, bb.ColumnDefId, bb.OutputCode, mv.Id AS MvId
                                                             FROM {BND} AS bb
                                                             ' + CASE WHEN (SELECT COUNT(*) FROM @acc AS a WHERE a.RvIds <> N'') >= 10 THEN N'INNER HASH ' ELSE N'' END
                + N'JOIN calc.MethodologyVersion AS mv ON mv.MethodologyId = bb.MethodologyId
                                                            WHERE bb.IsActive = 1 AND bb.SetId = ' + @held + N'{BPKbb} AND bb.TableDefId = ti.TableDefId AND bb.ColumnDefId IN (' + STUFF(@rvIds, 1, 2, N'') + N')
                                                              AND REPLACE(bb.MatchJson, CHAR(32), N'''') = N''{}'') AS b
                                               ON b.MvId = cr.MethodologyVersionId AND b.OutputCode = cr.OutputCode
                                          WHERE ru.ProjectId = d.ProjectId AND ru.Status = N''Current'' AND ru.PeriodKey = ti.PeriodKey
                                            AND (ru.DocumentId = d.Id
                                                 OR (ru.DocumentId IS NULL AND NOT EXISTS (SELECT 1 FROM {RUN} AS ru2
                                                      WHERE ru2.ProjectId = d.ProjectId AND ru2.Status = N''Current''
                                                        AND ru2.DocumentId = d.Id AND ru2.PeriodKey = ti.PeriodKey)))
                                            AND (cr.TableInstanceId = ti.Id
 OR cr.TableInstanceId IS NULL)'
                -- Every calculated column routed: a row of a year sheet takes orv, so the run of the month looked at is not read for it.
                + CASE WHEN @rvIds = @orvIds THEN N' AND NOT (' + @owner + N')' ELSE N'' END + N') AS u
                                    GROUP BY u.SourceRowKey, u.BindingId, u.ColumnDefId, u.Own, u.SubstanceEntryId) AS g
                              GROUP BY g.SourceRowKey, g.BindingId, g.ColumnDefId) AS t) AS q' + @spJoin + @rvSlot + N'
                  GROUP BY q.SourceRowKey' + @rvTail + N') AS rvx ON rvx.SourceRowKey = r0.RowKey
             WHERE r0.PeriodKey = ti.PeriodKey AND r0.TableInstanceId = ti.Id AND r0.IsDeleted = 0) AS r';
            SET @select = @selectRv;
        END
        ELSE IF @rvIds <> N'' AND @rvPred = 1
        BEGIN
            SET @rvApply = N'
OUTER APPLY (SELECT ' + STUFF(@rvAgg, 1, 2, N'') + N'
             FROM (SELECT t.ColumnDefId, RIGHT(N''0000000000'' + CAST(t.BindingId AS nvarchar(10)), 10) + COALESCE(CONVERT(nvarchar(60), t.Total), N''N'') AS Pack
                   FROM (SELECT g.BindingId, g.ColumnDefId,
                                CASE WHEN MAX(g.Own) = 1
                                     THEN CASE WHEN MAX(CASE WHEN g.Own = 1 THEN g.Amb END) = 1 THEN NULL ELSE SUM(CASE WHEN g.Own = 1 THEN g.SubTotal END) END
                                     ELSE CASE WHEN MAX(CASE WHEN g.Own = 0 THEN g.Amb END) = 1 THEN NULL ELSE SUM(CASE WHEN g.Own = 0 THEN g.SubTotal END) END
                                END AS Total
                         FROM (SELECT u.BindingId, u.ColumnDefId, u.Own, MIN(u.Value) AS SubTotal,
                                      CASE WHEN MIN(u.Value) <> MAX(u.Value) OR MIN(u.UnitId) <> MAX(u.UnitId) THEN 1 ELSE 0 END AS Amb
                               FROM (SELECT b.Id AS BindingId, b.ColumnDefId, cr.SubstanceEntryId, cr.Value, cr.UnitId,
                                            CASE WHEN cr.TableInstanceId IS NULL THEN 0 ELSE 1 END AS Own
                                     FROM {BND} AS b
                                     JOIN calc.MethodologyVersion AS mv ON mv.MethodologyId = b.MethodologyId
                                     JOIN {CR} AS cr ON cr.PeriodKey = ti.PeriodKey AND cr.DocumentId = d.Id
                                          AND cr.MethodologyVersionId = mv.Id AND cr.OutputCode = b.OutputCode AND cr.SourceRowKey = r.RowKey
                                     JOIN (SELECT ru.Id FROM {RUN} AS ru
                                            WHERE ru.ProjectId = d.ProjectId AND ru.Status = N''Current'' AND ru.PeriodKey = ti.PeriodKey
                                              AND (ru.DocumentId = d.Id
                                                   OR (ru.DocumentId IS NULL AND NOT EXISTS (SELECT 1 FROM {RUN} AS ru2
                                                        WHERE ru2.ProjectId = d.ProjectId AND ru2.Status = N''Current''
                                                          AND ru2.DocumentId = d.Id AND ru2.PeriodKey = ti.PeriodKey)))) AS rr
                                          ON rr.Id = cr.CalculationRunId
                                     WHERE b.IsActive = 1 AND b.SetId = ' + @held + N'{BPKb} AND b.TableDefId = ti.TableDefId AND b.ColumnDefId IN (' + STUFF(@rvIds, 1, 2, N'') + N')
                                       AND (cr.TableInstanceId = ti.Id OR cr.TableInstanceId IS NULL)';
            -- Every calculated column routed: a row of a year sheet takes orv, so the run of the month looked at is not read for it.
            IF @rvIds = @orvIds
                SET @rvApply = @rvApply + N' AND NOT (' + @owner + N')';
            SET @rvApply = @rvApply + N'
                                       AND (REPLACE(b.MatchJson, CHAR(32), N'''') = N''{}''
                                            OR (ISJSON(b.MatchJson) = 1 AND LEFT(LTRIM(b.MatchJson), 1) = N''{''
                                                AND NOT EXISTS (SELECT 1 FROM OPENJSON(CASE WHEN ISJSON(b.MatchJson) = 1 THEN b.MatchJson ELSE N''{}'' END) AS j
                                                     WHERE NOT EXISTS (SELECT 1 FROM doc.CellValue AS m
                                                          WHERE m.PeriodKey = r.PeriodKey AND m.TableRowId = r.Id
                                                            AND CAST(m.ColumnDefId AS nvarchar(20)) = j.[key] COLLATE Latin1_General_BIN2
                                                            AND COALESCE(m.ValueString, CONVERT(nvarchar(64), m.ValueNumeric), CONVERT(nvarchar(20), m.ValueRegistryEntryId),
                                                                         CASE m.ValueBool WHEN 1 THEN N''True'' WHEN 0 THEN N''False'' END) COLLATE Latin1_General_BIN2
                                                              = CASE WHEN j.[type] = 3 THEN CASE j.[value] WHEN N''true'' THEN N''True'' ELSE N''False'' END ELSE j.[value] END COLLATE Latin1_General_BIN2))))) AS u
                               GROUP BY u.BindingId, u.ColumnDefId, u.Own, u.SubstanceEntryId) AS g
                         GROUP BY g.BindingId, g.ColumnDefId) AS t) AS q' + @spJoin + N') AS rv';
            SET @joins = @joins + @rvApply;
            SET @select = @selectRv;
        END
        -- ✎ L5b: owner-period run numbers of the routed Calculated columns (orv), the same set-based read (and the same order) as in the _vN proc: the sheet
        -- ORIGINAL instance of a Layout = 1 table in the owner period (slot map fm, scope of the project), the Current run of THAT period,
        -- the bindings of the instance's own version. Without routed Calculated columns the text is as before L5.
        IF @orvPack <> N''
            SET @joins = @joins + N'
LEFT HASH JOIN (SELECT k.ProjectId, k.DocumentId, k.Yr, k.SourceRowKey' + @orvExprs + N'
                  FROM (SELECT q.ProjectId, q.DocumentId, q.Yr, q.SourceRowKey' + @orvPack + N'
                          FROM (SELECT t.ProjectId, t.DocumentId, t.Yr, t.SourceRowKey, t.Slot,
                                       CAST(t.BindingId AS binary(4)) + CAST(CASE WHEN t.Total IS NULL THEN 0 ELSE 1 END AS binary(1))
                                       + CAST(COALESCE(t.Total, 0) AS binary(20)) AS Pack
                                  FROM (SELECT g.ProjectId, g.DocumentId, g.Yr, g.SourceRowKey, g.BindingId, g.Slot,
                                               CASE WHEN MAX(g.Own) = 1
                                                    THEN CASE WHEN MAX(CASE WHEN g.Own = 1 THEN g.Amb END) = 1 THEN NULL ELSE SUM(CASE WHEN g.Own = 1 THEN g.SubTotal END) END
                                                    ELSE CASE WHEN MAX(CASE WHEN g.Own = 0 THEN g.Amb END) = 1 THEN NULL ELSE SUM(CASE WHEN g.Own = 0 THEN g.SubTotal END) END
                                               END AS Total
                                          FROM (SELECT u.ProjectId, u.DocumentId, u.Yr, u.SourceRowKey, u.BindingId, u.Slot, u.Own, MIN(u.Value) AS SubTotal,
                                                       CASE WHEN MIN(u.Value) <> MAX(u.Value) OR MIN(u.UnitId) <> MAX(u.UnitId) THEN 1 ELSE 0 END AS Amb
                                                  FROM (SELECT od.ProjectId, oi.DocumentId, oi.PeriodKey / 100 AS Yr, cr.SourceRowKey, b.Id AS BindingId, b.Slot,
                                                               cr.SubstanceEntryId, cr.Value, cr.UnitId,
                                                               CASE WHEN cr.TableInstanceId IS NULL THEN 0 ELSE 1 END AS Own
                                                          FROM doc.TableInstance AS oi
                                                          JOIN doc.Document AS od ON od.Id = oi.DocumentId'
                    + CASE WHEN @scopeC = N'' THEN N'' ELSE N'
                                                          LEFT JOIN rpt.ViewProjectScope AS ovps ON ovps.TemplateId = ' + CAST(COALESCE(@tid, 0) AS nvarchar(10))
                                                          + N' AND ovps.ProjectId = od.ProjectId' END + N'
                                                          LEFT JOIN (SELECT ProjectId, PeriodKey / 100 AS Yr, MIN(PeriodKey) AS AnchorKey
                                                                       FROM doc.Period GROUP BY ProjectId, PeriodKey / 100) AS pa
                                                                 ON pa.ProjectId = od.ProjectId AND pa.Yr = oi.PeriodKey / 100' + @ownerState + N'
                                                          JOIN {RUN} AS ru ON ru.ProjectId = od.ProjectId AND ru.Status = N''Current'' AND ru.PeriodKey = oi.PeriodKey
                                                               AND (ru.DocumentId = od.Id
                                                                    OR (ru.DocumentId IS NULL AND NOT EXISTS (SELECT 1 FROM {RUN} AS ru2
                                                                         WHERE ru2.ProjectId = od.ProjectId AND ru2.Status = N''Current''
                                                                           AND ru2.DocumentId = od.Id AND ru2.PeriodKey = oi.PeriodKey)))
                                                          INNER LOOP JOIN {CR} AS cr ON cr.PeriodKey = oi.PeriodKey AND cr.DocumentId = od.Id AND cr.CalculationRunId = ru.Id
                                                               AND (cr.TableInstanceId = oi.Id OR cr.TableInstanceId IS NULL)
                                                          INNER HASH JOIN (SELECT bb.Id, bb.TableDefId, bb.ColumnDefId, bb.OutputCode, bb.SetId, mv.Id AS MvId, fm.Slot, fm.Mo, fm.Scope{BPKcol}' + CASE WHEN @rvPred = 1 THEN rpt.fn_OwnerConditionSql('N', NULL, NULL) ELSE N'' END + N'
                                                                  FROM {BND} AS bb
                                                                  JOIN rpt.ViewSlot AS fm ON fm.ViewName = ' + @vnLit + N' AND fm.ColumnDefId = bb.ColumnDefId AND fm.Mo IS NOT NULL
                                                                  INNER HASH JOIN calc.MethodologyVersion AS mv ON mv.MethodologyId = bb.MethodologyId
                                                                 WHERE bb.IsActive = 1 AND bb.TableDefId IN (' + COALESCE(@rcTids, N'0') + N') AND bb.ColumnDefId IN (' + STUFF(@orvIds, 1, 2, N'') + N')' + CASE WHEN @rvPred = 1 THEN N'' ELSE N'
                                                                   AND REPLACE(bb.MatchJson, CHAR(32), N'''') = N''{}''' END + N') AS b
                                                               ON b.MvId = cr.MethodologyVersionId AND b.OutputCode = cr.OutputCode AND b.TableDefId = oi.TableDefId AND b.SetId = ' + REPLACE(REPLACE(@held, N'a.ApprovedBindingSetId', N'oa.ApprovedBindingSetId'), N'ti.TableDefId', N'oi.TableDefId') + N'{BPKoi}
                                                               AND ((b.Mo > 0 AND oi.PeriodKey % 100 = b.Mo) OR (b.Mo = 0 AND oi.PeriodKey = pa.AnchorKey))'
                    + CASE WHEN @scopeC = N'' THEN N'' ELSE N' AND b.Scope IN (0, COALESCE(ovps.Scope, 0))' END
                    + CASE WHEN @rvPred = 1 THEN rpt.fn_OwnerConditionSql('JOIN', COALESCE(@rcTids, N'0'), STUFF(@orvIds, 1, 2, N'')) ELSE N'' END + N'
                                                         WHERE oi.TableDefId IN (' + COALESCE(@rcTids, N'0') + N') AND oi.SheetCopyId IS NULL' + CASE WHEN @rvPred = 1 THEN rpt.fn_OwnerConditionSql('WHERE', NULL, NULL) ELSE N'' END + N') AS u
                                                 GROUP BY u.ProjectId, u.DocumentId, u.Yr, u.SourceRowKey, u.BindingId, u.Slot, u.Own, u.SubstanceEntryId) AS g
                                         GROUP BY g.ProjectId, g.DocumentId, g.Yr, g.SourceRowKey, g.BindingId, g.Slot) AS t) AS q
                         GROUP BY q.ProjectId, q.DocumentId, q.Yr, q.SourceRowKey' + @orvTail + N') AS k' + @orvEnd + N') AS orv
       ON ' + @owner + N' AND orv.ProjectId = d.ProjectId AND orv.DocumentId = ti.DocumentId AND orv.Yr = ti.PeriodKey / 100 AND orv.SourceRowKey = r.RowKey';

        SET @pkExpr = CASE WHEN @rowApply = N'' THEN N'r.PeriodKey' ELSE N'ti.PeriodKey' END;
        SET @fromSql = CASE WHEN @rowApply = N'' AND @joins NOT LIKE N'% HASH JOIN %' AND @joins NOT LIKE N'% LOOP JOIN %' THEN N'FROM doc.TableInstance AS ti
JOIN doc.TableRow      AS r ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id AND r.IsDeleted = 0
JOIN doc.Document      AS d ON d.Id = ti.DocumentId
JOIN doc.Project       AS p ON p.Id = d.ProjectId' + @stateJoin
            ELSE N'FROM doc.TableInstance AS ti
JOIN doc.Document      AS d ON d.Id = ti.DocumentId
JOIN doc.Project       AS p ON p.Id = d.ProjectId' + @stateJoin + N'{SHEET}' + CASE WHEN @rowApply <> N'' THEN @rowApply ELSE N'
JOIN doc.TableRow      AS r ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id AND r.IsDeleted = 0' END END;
        -- B129 Z2: скоуп рядка (vsc) - лише коли вʼюха має проєктні скоупи (без них текст як до B129).
        IF @spJoin <> N'' OR COALESCE(@rowScope, N'') <> N''
            SET @fromSql = REPLACE(@fromSql, N'JOIN doc.Project       AS p ON p.Id = d.ProjectId',
                                   N'JOIN doc.Project       AS p ON p.Id = d.ProjectId
LEFT JOIN rpt.ViewProjectScope AS vsc ON vsc.TemplateId = ' + CAST(COALESCE(@tid, 0) AS nvarchar(10)) + N' AND vsc.ProjectId = d.ProjectId');

        -- ⛔ RS (копії аркушів, людина 03.11): стан подання — СВОЄЇ копії; номер у групі і назва «<Назва> N» (мова en, інакше
        -- код аркуша). Назва аркуша кожної версії групи — літерал у CASE за таблицею; група шукається за аркушем версії рядка.
        SET @sheetNameCase = N'CASE ti.TableDefId' + (SELECT N' WHEN ' + CAST(x.TableDefId AS nvarchar(10)) + N' THEN N'''
                                    + REPLACE(COALESCE(JSON_VALUE(CASE WHEN ISJSON(sn.NameL10n) = 1 THEN sn.NameL10n END, N'$.en'), sn.Code), N'''', N'''''') + N''''
                           FROM @gt AS x JOIN cfg.SheetDef AS sn ON sn.Id = x.SheetDefId
                           WHERE x.TableDefId IN (SELECT TableDefId FROM @gx) ORDER BY x.TableDefId FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)') + N' END';
        SET @copyCols = CONCAT(N',
       CAST(COALESCE(dsh.CopyOrdinal, 1) AS smallint) AS _SheetCopyOrdinal,
       CONCAT(COALESCE(JSON_VALUE(gsn.NameOverride, N''$.en''), ', @sheetNameCase, N'),
              CASE WHEN ti.SheetCopyId IS NOT NULL OR COALESCE(gsn.HasCopies, 0) = 1
                   THEN CONCAT(N'' '', COALESCE(dsh.CopyOrdinal, 1)) ELSE N'''' END) AS _SheetDisplayName');
        -- ✎ b29 (rpt-sheetname-perf): група аркушів — наборове з'єднання за (документ, аркуш рядка), не корельований агрегат на рядок.
        SET @sheetGroupJoin = CONCAT(N'
LEFT JOIN (SELECT g.DocumentId, g.SheetDefId,
                  MAX(CASE WHEN g.CopyOfId IS NULL AND ISJSON(g.NameOverrideL10n) = 1 THEN g.NameOverrideL10n END) AS NameOverride,
                  MAX(CASE WHEN g.CopyOfId IS NOT NULL THEN 1 ELSE 0 END) AS HasCopies
             FROM doc.DocumentSheet AS g GROUP BY g.DocumentId, g.SheetDefId) AS gsn ON gsn.DocumentId = d.Id AND gsn.SheetDefId = ', @sheetCase);
        -- The sheet of an instance is read before its rows: a join hint in the joins below fixes the order of all joins of the view, and after
        -- the rows it was read once a row (pages of doc.DocumentSheet each time). Without a hint the order is free and the place is the old one.
        SET @sheetGroupJoin = N'
LEFT JOIN doc.DocumentSheet AS dsh ON dsh.Id = ti.SheetCopyId' + @sheetGroupJoin;
        IF CHARINDEX(N'{SHEET}', @fromSql) > 0
            SELECT @fromSql = REPLACE(@fromSql, N'{SHEET}', @sheetGroupJoin), @sheetGroupJoin = N'';

        SET @selHeadB1 = CONCAT(
N'SELECT p.Id AS _ProjectId, p.Code AS _ProjectCode,
       d.Id AS _DocumentId, d.BusinessKey AS _DocumentKey,
       ', @pkExpr, N' AS _PeriodKey,
       CAST(COALESCE(a.Status, 0) AS tinyint) AS _Status,
       r.Id AS _RowId, r.RowKey AS _RowKey, r.Ordinal AS _RowOrdinal,
       ', @verCase, N' AS _TemplateVersion');
        SET @selHeadB2 = CONCAT(@copyCols, N',
       CAST(');
        SET @selHead = CONCAT(@selHeadB1, @select, @selHeadB2);
        -- ✎ B138 (B75, D-537): _WorkflowMode - режим погодження версії РЯДКА (CASE за таблицею рядка, як _TemplateVersion), а не
        -- версії з параметра процедури; ОСТАННЬОЮ колонкою обох гілок. _Status не змінюється.
        -- ✎ B138 / B146 (D-536, людина 16.11): _RecalculatedAfterSubmission - аркуш рядка поданий і після подання перерахований
        -- (rpt.fn_RecalculatedAfterSubmission, приєднана за станом a.Id); ОСТАННЬОЮ колонкою обох гілок, після _WorkflowMode.
        -- F161: what the row is, of the version of the row (rpt.fn_RowColumnsSql); after everything else.
        SET @rowCols = rpt.fn_RowColumnsSql(@tids);
        -- F170: as in the versioned view. A link that is a link in the newest version only is text here and has no name beside it.
        SET @links = (SELECT c.Code AS c, c.LastType AS k, SUBSTRING(t.Txt, LEN(@lead + N'.'), LEN(t.Txt) - LEN(@lead + N'.') + 1 - LEN(N' AS ' + QUOTENAME(c.Code))) AS e
                        FROM @cols AS c JOIN @acc AS a ON a.Seq = c.Seq CROSS APPLY (SELECT a.Sel AS Txt) AS t
                       WHERE c.LastType IN (5, 7) AND c.LastIsMonth = 0 AND c.Conflict = 0 ORDER BY c.Seq FOR JSON PATH);
        -- The names of month columns with any other code: rpt.<view>_mm gives each a column of its own BESIDE all columns of this view, as long as a
        -- number also where it is empty. Its rows are sorted too, so the names here leave room for them.
        DELETE FROM @mf;
        IF EXISTS (SELECT 1 FROM @ci WHERE IsMonth = 1)
        BEGIN
            DECLARE @groupIds nvarchar(max) = N'[' + @tids + N']';
            INSERT INTO @mf (Code, Name, Mo, Born)
            SELECT f.Code, f.Name, f.MonthNumber, f.Born FROM rpt.fn_MonthNames(@groupIds) AS f WHERE f.RuleNo > 0;
        END
        DECLARE @nameBytes int = (SELECT w.NameBytes FROM rpt.fn_ViewRowBytes(@vc) AS w)
            - COALESCE((SELECT SUM(f.W) FROM (SELECT MAX(CASE WHEN c.LastType = 0 OR c.Conflict = 1 THEN 72 ELSE 19 END) AS W
                                                FROM @mf AS m JOIN @cols AS c ON c.Code = m.Code GROUP BY m.Name) AS f), 0);
        SELECT @nameCols = n.Sql, @namesOut = n.LeftOut, @nameJoins = n.Joins FROM rpt.fn_NameColumnsSql(@tids, @view, 1005 - @n - @extra, @nameBytes, @links, CONCAT(@select, @selectText)) AS n;
        SET @tail = CONCAT(N' AS bit) AS _IsArchived,
       ', @wfCase, N' AS _WorkflowMode,
       ISNULL(ras.Marked, 0) AS _RecalculatedAfterSubmission', @rowCols, @nameCols, N'
', @fromSql, N'
LEFT JOIN rpt.fn_RecalculatedAfterSubmission() AS ras ON ras.ApprovalStateId = a.Id', @lateJoin, @sheetGroupJoin, @joins, CASE WHEN @rowCols <> N'' THEN N'
LEFT JOIN cfg.RowDef AS rwd WITH (FORCESEEK (UQ_RowDef (TableDefId, RowKey))) ON rwd.TableDefId = ti.TableDefId AND rwd.RowKey = r.RowKey
OUTER APPLY rpt.fn_MonthUnder(rwd.ParentRowDefId) AS rup
LEFT JOIN rpt.fn_TotalRows() AS tot ON tot.RowDefId = rwd.Id' ELSE N'' END, @nameJoins, N'
WHERE ti.TableDefId IN (', @tids, N')',
             -- b14 (D-579, review L-7): empty mirror rows of year-scoped PerPeriodInstance tables, and what the page does not show (as in the versioned view)
             CASE WHEN @ysTids IS NULL THEN N'' ELSE CONCAT(N'
  AND (ti.TableDefId NOT IN (', @ysTids, N')
       OR (ti.PeriodKey = (SELECT MIN(yp.PeriodKey) FROM doc.Period AS yp WHERE yp.ProjectId = d.ProjectId AND yp.PeriodKey / 100 = ti.PeriodKey / 100)
       OR (ti.SheetCopyId IS NOT NULL OR p.PeriodKind <> 0) AND EXISTS (SELECT 1 FROM doc.CellValue AS yc WHERE yc.PeriodKey = r.PeriodKey AND yc.TableRowId = r.Id AND yc.IsEmpty = 0)))') END,
             -- R4: the rows added after the approval, as in the versioned view; asked only for the versions that can have them.
             CASE WHEN @lateTids IS NULL THEN N'' ELSE CONCAT(N'
  AND (ti.TableDefId NOT IN (', @lateTids, N')
       OR NOT (ISNULL(a.ApprovedRowMark, 9223372036854775807) < r.Id AND EXISTS (SELECT 1 FROM rpt.fn_LateRow(0, r.Id, a.ApprovedRowMark, 0, 0, ti.SheetCopyId, d.ProjectId, ti.PeriodKey, ti.Id) AS late)))') END,
             CASE WHEN COALESCE(@rowScope, N'') = N'' THEN N'' ELSE CONCAT(N' AND (ti.TableDefId IN (', @baseTids, N')', @rowScope, N')') END);
        -- R-1 (D-498): the replacement touches the tail only (FROM/JOIN/APPLY/WHERE). It holds no literals with names (view names
        -- in @vnLit are sanitised to [A-Za-z0-9_]), so REPLACE changes table names only. doc.Document, doc.Project, doc.Period,
        -- doc.DocumentSheet, wf.*, calc.*, cfg.*, rpt.ViewSlot are not archived (03-archive-proc.sql). The archive branch takes
        -- the months that lie in the archive (rpt.fn_ArchivedMonths), the hot branch all the others: a return under way or cut off
        -- leaves a part of the year in doc.*.
        -- AN-163 seeks doc.CellValue through its clustered B-tree (FORCESEEK); arc.CellValue is a clustered columnstore, where
        -- that hint is an error ("cannot be used with the column store index"), so the archive tail drops it.
        -- ✎ P5 (project-window §10.4): the calculation fragment carries {CR}/{RUN}/{BND} placeholders - the hot tail gets the
        -- live calc.*/cfg.* (text as before), the archive tail the effective sources arc.v_Calc*Eff (the snapshot of a period
        -- with a marker: a binding changed after the transfer does not change archived numbers) - rpt.fn_ViewBranchSources.
        SET @tailArc = rpt.fn_ViewBranchSources(@tail, 1)
                     + N'
  AND am.PeriodKey = ti.PeriodKey';
        SET @tail = rpt.fn_ViewBranchSources(@tail, 0) + N'
  AND ISNULL(am.PeriodKey, 0) <> ti.PeriodKey';
        SET @sql = CONCAT(
N'CREATE OR ALTER VIEW rpt.', QUOTENAME(@view), N'
AS
', @marker, N': ', @header, N'. Не редагувати руками.', rpt.fn_NamesLeftOutLine(@namesOut), N'
', @selHead, N'0', @tail, N'
UNION ALL
', @selHead, N'1', @tailArc, N';');

        SET @warning = CASE WHEN @conflictCodes = N'' THEN NULL
                            ELSE LEFT(CONCAT(N'type conflict across versions, exposed as nvarchar: ', @conflictCodes), 2000) END;

        -- The row the view gives is too wide too, so a source with one row a year cannot group it: the view beside gives the same rows with
        -- the numbers in blocks, made in each branch, below the UNION. Together in a block: columns of one month and of one kind.
        SET @besideMark = @marker + N', numbers in blocks';
        IF @blk = 1 AND @outBytes > @outFit
        BEGIN
            DECLARE @nl nvarchar(20) = N',
       ';
            INSERT INTO @blkCol (Seq, Code, Grp, Slot, Expr)
            SELECT k.Seq, c.Code, CASE WHEN c.LastIsMonth = 1 THEN COALESCE(c.LastMonthNo, 0) ELSE 0 END * 10 + CASE WHEN a.Typed = 1 THEN 2 WHEN c.LastType IN (6, 8) THEN 1 ELSE 0 END,
                   NULL, SUBSTRING(t.Txt, LEN(@nl + N'.'), LEN(t.Txt) - LEN(@nl + N'.') + 1 - LEN(N' AS ' + QUOTENAME(c.Code)))
              FROM @no AS k JOIN @cols AS c ON c.Seq = k.Seq JOIN @acc AS a ON a.Seq = k.Seq
             CROSS APPLY (SELECT CASE WHEN @rvIds <> N'' THEN a.SelRv ELSE a.Sel END AS Txt) AS t;

            -- A data set keeps the PLACES of its numbers in its text and is made again after this view, minutes later or not at all. So a column
            -- keeps its place for ever, a new one gets a place after the last of its group, and that of a retired one stays empty. Where that
            -- cannot be promised (the first map; a map that is not the one the view was made with; a column with another month, kind or type) the
            -- map begins anew and the blocks get another NAME: a data set made before fails then, it cannot take the number of a neighbour.
            SET @besideTok = (SELECT TOP (1) SUBSTRING(c.name, 5, 20) FROM sys.columns AS c WHERE c.object_id = OBJECT_ID(N'rpt.' + QUOTENAME(@beside)) AND c.name LIKE N'[_]b0[_]%');
            INSERT INTO @oldSlot (ColumnDefId, Slot, Grp, Gone, Code)
            SELECT vs.ColumnDefId, vs.Slot, COALESCE(vs.Mo, -1), vs.Scope, cd.Code FROM rpt.ViewSlot AS vs LEFT JOIN cfg.ColumnDef AS cd ON cd.Id = vs.ColumnDefId WHERE vs.ViewName = @beside;
            SET @besideMap = CONCAT(N'map ', @besideTok, N' ', CONVERT(varchar(64), HASHBYTES('SHA2_256', COALESCE((
                SELECT CONCAT(o.ColumnDefId, N':', o.Slot, N':', o.Grp, N':', o.Gone, N':', o.Code, N';') AS [text()] FROM @oldSlot AS o ORDER BY o.ColumnDefId, o.Slot
                   FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N'')), 2));
            IF @besideTok IS NULL OR CHARINDEX(@besideMap, COALESCE(OBJECT_DEFINITION(OBJECT_ID(N'rpt.' + QUOTENAME(@beside))), N'')) = 0
               OR EXISTS (SELECT 1 FROM @blkCol AS b JOIN @oldSlot AS o ON o.Code = b.Code AND o.Gone = 0 WHERE o.Grp <> b.Grp)
               OR EXISTS (SELECT 1 FROM @cols AS c JOIN @oldSlot AS o ON o.Code = c.Code AND o.Gone = 0 WHERE c.Seq NOT IN (SELECT b.Seq FROM @blkCol AS b))
            BEGIN
                DELETE FROM @oldSlot;
                SET @besideTok = LOWER(LEFT(REPLACE(CONVERT(nvarchar(36), NEWID()), N'-', N''), 12));
            END
            UPDATE b SET Slot = o.Slot FROM @blkCol AS b JOIN (SELECT Code, Grp, MIN(Slot) AS Slot FROM @oldSlot GROUP BY Code, Grp) AS o ON o.Code = b.Code AND o.Grp = b.Grp;
            -- The map keeps block * 50 + place whatever the size is. Free - the places left in the last block of the group.
            DECLARE @lastBlk int = COALESCE((SELECT MAX(Slot) / 50 FROM @oldSlot), -1);
            WITH l AS (SELECT Grp, MAX(Slot) AS Slot, CASE WHEN MAX(Slot) % 50 < @size - 1 THEN @size - 1 - MAX(Slot) % 50 ELSE 0 END AS Free FROM @oldSlot GROUP BY Grp),
            n AS (SELECT b.Seq, b.Grp, l.Slot AS LastSlot, COALESCE(l.Free, 0) AS Free, CAST(ROW_NUMBER() OVER (PARTITION BY b.Grp ORDER BY b.Seq) AS int) AS Rn
                    FROM @blkCol AS b LEFT JOIN l ON l.Grp = b.Grp WHERE b.Slot IS NULL),
            p AS (SELECT n.Seq, n.LastSlot + n.Rn AS Slot FROM n WHERE n.Rn <= n.Free
                   UNION ALL
                  SELECT n.Seq, (@lastBlk + CAST(DENSE_RANK() OVER (ORDER BY n.Grp, (n.Rn - n.Free - 1) / @size) AS int)) * 50 + (n.Rn - n.Free - 1) % @size FROM n WHERE n.Rn > n.Free)
            UPDATE b SET Slot = p.Slot FROM @blkCol AS b JOIN p ON p.Seq = b.Seq;
            INSERT INTO @newSlot (ColumnDefId, Slot, Grp, Gone, Code) SELECT i.ColId, b.Slot, b.Grp, 0, i.Code FROM @blkCol AS b JOIN @ci AS i ON i.Code = b.Code;
            INSERT INTO @newSlot (ColumnDefId, Slot, Grp, Gone, Code)
            SELECT o.ColumnDefId, o.Slot, o.Grp, 1, o.Code FROM @oldSlot AS o WHERE NOT EXISTS (SELECT 1 FROM @newSlot AS n WHERE n.ColumnDefId = o.ColumnDefId AND n.Slot = o.Slot);
            SET @besideMap = CONCAT(N'map ', @besideTok, N' ', CONVERT(varchar(64), HASHBYTES('SHA2_256', COALESCE((
                SELECT CONCAT(o.ColumnDefId, N':', o.Slot, N':', o.Grp, N':', o.Gone, N':', o.Code, N';') AS [text()] FROM @newSlot AS o ORDER BY o.ColumnDefId, o.Slot
                   FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N'')), 2));
            SET @besideSel = COALESCE((SELECT CASE WHEN @rvIds <> N'' THEN a.SelRv ELSE a.Sel END AS [text()] FROM @acc AS a
                                        WHERE a.Seq NOT IN (SELECT k.Seq FROM @no AS k) ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N'')
                           + CASE WHEN @rvIds <> N'' THEN @selectTextRv ELSE @selectText END
                           + (SELECT @nl + N'CAST(' + STUFF((SELECT CASE WHEN x.Expr IS NULL THEN N' + CAST(0x00 AS binary(20))' ELSE N' + ISNULL(CAST(' + x.Expr + N' AS binary(20)), 0x00)' END
                                                               FROM (SELECT DISTINCT Slot FROM @newSlot) AS e LEFT JOIN @blkCol AS x ON x.Slot = e.Slot WHERE e.Slot / 50 = b.Blk
                                                              ORDER BY e.Slot FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 3, N'')
                                     + N' AS varbinary(1000)) AS [_b' + CAST(b.Blk AS nvarchar(5)) + N'_' + @besideTok + N']'
                                FROM (SELECT DISTINCT Slot / 50 AS Blk FROM @newSlot) AS b ORDER BY b.Blk FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)');
            SET @besideSql = CONCAT(
N'CREATE OR ALTER VIEW rpt.', QUOTENAME(@beside), N'
AS
', @besideMark, N': ', @header, N'. Do not edit. Only the data sets read it; reports take rpt.', QUOTENAME(@view), N'; ', @besideMap, N'
', @selHeadB1, @besideSel, @selHeadB2, N'0', @tail, N'
UNION ALL
', @selHeadB1, @besideSel, @selHeadB2, N'1', @tailArc, N';');
        END
        SET @besideOld = OBJECT_DEFINITION(OBJECT_ID(N'rpt.' + QUOTENAME(@beside)));
        IF (@besideOld IS NOT NULL AND CHARINDEX(@besideMark, @besideOld) = 0) OR EXISTS (SELECT 1 FROM @groups AS g3 WHERE g3.ViewName = @beside)
            SET @besideSql = NULL;   -- another view has this name or will get it: it is not touched, the data sets do without
        ELSE
        BEGIN
            IF @besideSql IS NULL
                DELETE FROM @newSlot;
            SET @besideDiff = CASE WHEN EXISTS (SELECT ColumnDefId, Slot, Grp, Gone FROM @newSlot EXCEPT SELECT ColumnDefId, Slot, Mo, Scope FROM rpt.ViewSlot WHERE ViewName = @beside)
                                     OR EXISTS (SELECT ColumnDefId, Slot, Mo, Scope FROM rpt.ViewSlot WHERE ViewName = @beside EXCEPT SELECT ColumnDefId, Slot, Grp, Gone FROM @newSlot)
                                   THEN 1 ELSE 0 END;
            IF @besideSql IS NULL AND @besideOld IS NOT NULL
                SET @besideSql = N'DROP VIEW rpt.' + QUOTENAME(@beside) + N';';
            ELSE IF SUBSTRING(@besideOld, CHARINDEX(@besideMark, @besideOld), LEN(@besideOld)) COLLATE Latin1_General_BIN2
                    = SUBSTRING(@besideSql, CHARINDEX(@besideMark, @besideSql), LEN(@besideSql)) COLLATE Latin1_General_BIN2
                SET @besideSql = NULL;
            IF @besideSql IS NOT NULL OR @besideDiff = 1
            BEGIN
                INSERT INTO @change (ViewName, Header, Ddl, MapDiff, MonthCodes) VALUES (@beside, @header, @besideSql, @besideDiff, NULL);
                INSERT INTO @changeBeside (No) VALUES (SCOPE_IDENTITY());
                IF @besideDiff = 1
                    INSERT INTO @changeSlot (ViewName, ColumnDefId, Slot, Mo, Scope)
                    SELECT @beside, ColumnDefId, Slot, Grp, Gone FROM @newSlot;
            END
        END
        IF @namesOut IS NOT NULL
            SET @warning = LEFT(CONCAT(@namesOut, N'; ' + @warning), 2000);   -- first: the health card reads the count
        SET @warning = CASE WHEN @tight IS NULL THEN @warning ELSE LEFT(@tight + COALESCE(N'; ' + @warning, N''), 2000) END;
        SET @existing = OBJECT_DEFINITION(OBJECT_ID(N'rpt.' + QUOTENAME(@view), N'V'));
        SET @pos = CHARINDEX(@marker, @existing);
        SET @ddl = CASE WHEN @existing IS NULL OR @pos = 0
                             OR SUBSTRING(@existing, @pos, LEN(@existing)) COLLATE Latin1_General_BIN2
                                <> SUBSTRING(@sql, CHARINDEX(@marker, @sql), LEN(@sql)) COLLATE Latin1_General_BIN2
                        THEN 1 ELSE 0 END;
        -- Q-17.slotmap: the view's rpt.ViewSlot rows must equal the wanted map (none for a view without routing); map and view
        -- are rewritten in ONE transaction (ALTER VIEW holds Sch-M until commit: no reader sees a view with a foreign map).
        SET @mapDiff = CASE WHEN EXISTS (SELECT ColumnDefId, Slot, Mo, Scope FROM @slot WHERE @useSlots = 1
                                         EXCEPT SELECT ColumnDefId, Slot, Mo, Scope FROM rpt.ViewSlot WHERE ViewName = @view)
                              OR EXISTS (SELECT ColumnDefId, Slot, Mo, Scope FROM rpt.ViewSlot WHERE ViewName = @view
                                         EXCEPT SELECT ColumnDefId, Slot, Mo, Scope FROM @slot WHERE @useSlots = 1)
                            THEN 1 ELSE 0 END;
        -- ✎ D-573: вʼюха «місяць - рядок» rpt.<вʼюха>_m поряд (rpt.usp_GenerateMonthView): місяць і тип - ОСТАННЬОЇ версії коду
        -- (@cols, як колонки широкої). Широка без змін - спершу питання, чи _m потрібен DDL.
        -- The year versions whose rows show every month in every period: all versions of the table, or their list for the rows of the view.
        -- HasMonths: a table with its months only in rows has no month columns, although it is read like one that has (LayoutKind).
        DECLARE @yearVersions nvarchar(max), @yearAll bit;
        SET @yearVersions = STUFF((SELECT N', N''' + REPLACE(g.VersionText, N'''', N'''''') + N'''' FROM @gt AS g
                                    WHERE g.TableDefId IN (SELECT TableDefId FROM @gx) AND g.HasMonths = 1
                                    ORDER BY g.TableDefId FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 2, N'');
        SET @yearAll = CASE WHEN EXISTS (SELECT 1 FROM @gt AS g WHERE g.TableDefId IN (SELECT TableDefId FROM @gx) AND g.HasMonths = 0) THEN 0 ELSE 1 END;
        DECLARE @monthVersions nvarchar(max);
        SET @monthVersions = STUFF((SELECT N', N''' + REPLACE(g.VersionText, N'''', N'''''') + N'''' FROM @gt AS g
                                     WHERE g.TableDefId IN (SELECT TableDefId FROM @gx) AND g.Rc = 0
                                     ORDER BY g.TableDefId FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 2, N'');
        IF @monthVersions IS NOT NULL AND NOT EXISTS (SELECT 1 FROM @gt AS g WHERE g.TableDefId IN (SELECT TableDefId FROM @gx) AND g.Rc = 1)
            SET @monthVersions = N'';
        SET @mCodes = (SELECT cc.Code AS c, CASE WHEN LastIsMonth = 1 AND LastMonthNo BETWEEN 1 AND 12 THEN LastMonthNo ELSE 0 END AS m,
                              CAST(CASE WHEN @yearVersions IS NULL THEN 0 ELSE 1 END AS tinyint) AS y, CASE WHEN @yearAll = 0 THEN @yearVersions END AS v, @monthVersions AS s,
                              (SELECT mf.Name AS n, mf.Mo AS m, mf.Born AS o FROM @mf AS mf WHERE mf.Code = cc.Code ORDER BY mf.Born, mf.Name FOR JSON PATH) AS f
                         FROM @cols AS cc FOR JSON PATH);
        SET @mNeed = 0;
        IF @ddl = 0
        BEGIN
            EXEC rpt.usp_GenerateMonthView @View = @view, @Header = @header, @Marker = @marker, @Codes = @mCodes, @DdlWrap = @ddlWrap,
                 @Apply = 0, @Action = @mAction OUTPUT;
            SET @mNeed = CASE WHEN @mAction IN (N'Created', N'Altered') THEN 1 ELSE 0 END;
            IF @mNeed = 0
            BEGIN
                EXEC rpt.usp_GenerateMonthView @View = @view, @Header = @header, @Marker = @marker, @Codes = @mCodes, @DdlWrap = @ddlWrap,
                     @Apply = 0, @Action = @mAction OUTPUT, @Full = 1;
                SET @mNeed = CASE WHEN @mAction IN (N'Created', N'Altered') THEN 1 ELSE 0 END;
            END
        END
        IF @ddl = 1 OR @mapDiff = 1 OR @mNeed = 1
        BEGIN
            INSERT INTO @change (ViewName, Header, Ddl, MapDiff, MonthCodes)
            VALUES (@view, @header, CASE WHEN @ddl = 1 THEN @sql END, @mapDiff, @mCodes);
            IF @mapDiff = 1
                INSERT INTO @changeSlot (ViewName, ColumnDefId, Slot, Mo, Scope)
                SELECT @view, ColumnDefId, Slot, Mo, Scope FROM @slot WHERE @useSlots = 1;
        END

        IF @existing IS NULL
            INSERT INTO @result VALUES (@view, N'Created', @warning);
        ELSE IF @ddl = 1 OR @mapDiff = 1
            INSERT INTO @result VALUES (@view, N'Altered', @warning);
        ELSE
            INSERT INTO @result VALUES (@view, N'Unchanged', @warning);

next_group:
        SELECT @cGroup = @g, @errView = @view, @changed = CASE WHEN EXISTS (SELECT 1 FROM @result AS x WHERE x.ViewName = @view) THEN 1 ELSE 0 END;
        FETCH NEXT FROM cur_views INTO @g, @header, @view;
        SET @fetched = @@FETCH_STATUS;
        IF @whole = 1 AND @fetched = 0
            CONTINUE;   -- all together after the last one

        -- The changes of the table just built (@whole: of all), and nothing else, under the locks of its views.
        BEGIN TRY
            SET @ddlStart = SYSUTCDATETIME();
            IF @whole = 1
            BEGIN
                DELETE FROM rpt.ViewProjectScope WHERE TemplateId = @tid;
                INSERT INTO rpt.ViewProjectScope (TemplateId, ProjectId, Scope) SELECT @tid, p.ProjectId, p.Scope FROM @ps AS p;
                DELETE FROM rpt.ViewFingerprint WHERE Kind = 'T' AND Id IN (SELECT x.TableDefId FROM @gt AS x WHERE x.TemplateId = @tid);   -- made for the old scopes
            END
            SET @changeNo = (SELECT MIN(No) FROM @change);
            WHILE @changeNo IS NOT NULL
            BEGIN
                SELECT @cView = ViewName, @cHeader = Header, @cSql = Ddl, @cMapDiff = MapDiff, @cCodes = MonthCodes FROM @change WHERE No = @changeNo;
                IF @cMapDiff = 1
                BEGIN
                    DELETE FROM rpt.ViewSlot WHERE ViewName = @cView;
                    INSERT INTO rpt.ViewSlot (ViewName, ColumnDefId, Slot, Mo, Scope)
                    SELECT ViewName, ColumnDefId, Slot, Mo, Scope FROM @changeSlot WHERE ViewName = @cView;
                END
                IF @cSql IS NOT NULL
                    EXEC sys.sp_executesql @ddlWrap, N'@d nvarchar(max)', @d = @cSql;
                IF NOT EXISTS (SELECT 1 FROM @changeBeside WHERE No = @changeNo)
                BEGIN
                    EXEC rpt.usp_GenerateMonthView @View = @cView, @Header = @cHeader, @Marker = @marker, @Codes = @cCodes, @DdlWrap = @ddlWrap,
                         @Apply = 1, @Action = @mAction OUTPUT;   -- ✎ D-573
                    EXEC rpt.usp_GenerateMonthView @View = @cView, @Header = @cHeader, @Marker = @marker, @Codes = @cCodes, @DdlWrap = @ddlWrap,
                         @Apply = 1, @Action = @mAction OUTPUT, @Full = 1;
                END
                SET @changeNo = (SELECT MIN(No) FROM @change WHERE No > @changeNo);
            END
            -- Done: a run after this one, if this one does not finish the template, goes on behind it.
            IF @whole = 0 AND @changed = 1 AND @tfp IS NOT NULL
            BEGIN
                SELECT @tableKey = MIN(x.TableDefId) FROM @gt AS x WHERE x.GroupId = @cGroup;
                SET @tableSig = rpt.fn_ViewsSig((SELECT @errView AS n FOR JSON PATH));
                UPDATE rpt.ViewFingerprint SET Fingerprint = @tfp, ViewsSig = @tableSig WHERE Kind = 'T' AND Id = @tableKey;
                IF @@ROWCOUNT = 0
                    INSERT INTO rpt.ViewFingerprint (Kind, Id, Fingerprint, ViewsSig) VALUES ('T', @tableKey, @tfp, @tableSig);
            END
            IF @each = 1
                COMMIT TRANSACTION;
        END TRY
        BEGIN CATCH
            -- PSS-10: Sch-M was not granted within @DdlLockTimeoutMs (1222), or a deadlock (1205): this table (@whole: every table) keeps its old
            -- views, all of them, and waits for the next run. Any other error is its own: it is named at the end, and the others go on.
            SET @errNo = ERROR_NUMBER();
            IF @entryTran > 0 OR (@whole = 1 AND @errNo NOT IN (1222, 1205))
            BEGIN
                IF @entryTran = 0 AND XACT_STATE() <> 0
                    ROLLBACK TRANSACTION;
                THROW;
            END
            SET @message = LEFT(ERROR_MESSAGE(), 600);
            IF XACT_STATE() <> 0
                ROLLBACK TRANSACTION;
            IF @errNo IN (1222, 1205)
            BEGIN
                INSERT INTO @waiting (ViewName) SELECT ViewName FROM @result WHERE ViewName = @errView OR @whole = 1;
                SET @waitNo = COALESCE(@waitNo, @errNo);
                -- Many tables held at once: after a minute of waiting the rest is only tried.
                SET @ddlSpent += DATEDIFF(MILLISECOND, @ddlStart, SYSUTCDATETIME());
                IF @ddlSpent > 60000
                    SET @ddlWrap = N'SET LOCK_TIMEOUT 100; EXEC sys.sp_executesql @d;';
            END
            ELSE
            BEGIN
                SET @kept = 1;
                SET @failure = COALESCE(@failure, CONCAT(N'rpt.usp_GenerateStableViews: the views of rpt.', @errView, N' were not made (error ', @errNo,
                    N') and keep the previous definitions; the other tables of the template are not touched by it. ',
                    CASE WHEN @errNo = 208 THEN N'A table they read is missing: apply the Sql scripts of this release in order and run it again.'
                         ELSE N'Remove the cause and run it again.' END, N' Detail: ', @message));
                DELETE FROM @result WHERE ViewName = @errView;
            END
        END CATCH
        DELETE FROM @change;
        DELETE FROM @changeBeside;
        DELETE FROM @changeSlot;
    END
    CLOSE cur_views;
    DEALLOCATE cur_views;

    DECLARE @waits int = (SELECT COUNT(*) FROM @waiting);
    -- The fingerprint of the template only when all its views were made (no 50409, 50422, nothing waits); then the marks of its tables go.
    IF @@TRANCOUNT = @entryTran   -- (@each, or all of them were rolled back)
        BEGIN TRANSACTION;
    IF @each = 1 AND @taken = 0
    BEGIN
        EXEC @lockRc = sys.sp_getapplock @Resource = @lockRes, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = @lockWait;
        IF @lockRc < 0 OR NOT EXISTS (SELECT 1 FROM rpt.ViewFingerprint AS w WHERE w.Kind = 'W' AND w.Id = @tid AND w.Fingerprint = @token)
            SET @taken = 1;
    END
    IF @taken = 1
    BEGIN
        ROLLBACK TRANSACTION;
        SET @message = CONCAT(N'rpt.usp_GenerateStableViews: another run took over the stable views of template ', @tid, N' after ',
            (SELECT COUNT(*) FROM @result) - @waits, N' of ', (SELECT COUNT(*) FROM @groups AS g2 WHERE g2.TemplateId = @tid),
            N' tables were done here; it reads the newer state and goes on with the rest. Run it again only if that one does not finish.');
        IF @Nested = 1
        BEGIN
            SELECT @ErrorNumber = 50423, @ErrorMessage = @message, @ResultJson = N'[]';
            RETURN;
        END;
        THROW 50423, @message, 1;
    END
    DELETE FROM rpt.ViewFingerprint WHERE Kind = 'W' AND Id = @tid;   -- an earlier run that still goes finds none and stops
    -- @kept: the old view of a table that could not be made does not know a new scope; the new views know the old ones too. So a project gets
    -- its new scope only if the old map has it already; all others keep what they had until the table can be made.
    IF @waits = 0 AND @scopeDiff = 1 AND @whole = 0
    BEGIN
        DECLARE @mapped TABLE (ProjectId int NOT NULL PRIMARY KEY, Scope int NOT NULL);
        INSERT INTO @mapped (ProjectId, Scope)
        SELECT p.ProjectId, p.Scope FROM @ps AS p
         WHERE @kept = 0 OR EXISTS (SELECT 1 FROM rpt.ViewProjectScope AS v WHERE v.TemplateId = @tid AND v.Scope = p.Scope);
        DELETE v FROM rpt.ViewProjectScope AS v
         WHERE v.TemplateId = @tid AND NOT EXISTS (SELECT 1 FROM @ps AS p WHERE p.ProjectId = v.ProjectId AND p.Scope = v.Scope)
           AND (@kept = 0 OR EXISTS (SELECT 1 FROM @mapped AS m WHERE m.ProjectId = v.ProjectId));
        INSERT INTO rpt.ViewProjectScope (TemplateId, ProjectId, Scope)
        SELECT @tid, p.ProjectId, p.Scope FROM @mapped AS p
         WHERE NOT EXISTS (SELECT 1 FROM rpt.ViewProjectScope AS v WHERE v.TemplateId = @tid AND v.ProjectId = p.ProjectId);
    END
    IF @tfp IS NOT NULL AND @clash IS NULL AND @failure IS NULL AND @waits = 0
    BEGIN
        DECLARE @tvs varchar(64) = rpt.fn_ViewsSig((SELECT g2.ViewName AS n FROM @groups AS g2 WHERE g2.TemplateId = @tid FOR JSON PATH));
        UPDATE rpt.ViewFingerprint SET Fingerprint = @tfp, ViewsSig = @tvs WHERE Kind = 'S' AND Id = @tid;
        IF NOT EXISTS (SELECT 1 FROM rpt.ViewFingerprint WHERE Kind = 'S' AND Id = @tid)
            INSERT INTO rpt.ViewFingerprint (Kind, Id, Fingerprint, ViewsSig) VALUES ('S', @tid, @tfp, @tvs);
        DELETE FROM rpt.ViewFingerprint WHERE Kind = 'T' AND Id IN (SELECT x.TableDefId FROM @gt AS x WHERE x.TemplateId = @tid);
    END
    COMMIT TRANSACTION;

    -- Before any other error: only this one makes the caller come again, and what is broken is said then too.
    IF @waits > 0
    BEGIN
        SET @message = LEFT(CONCAT(N'rpt.usp_GenerateStableViews: template ', @tid, N': ', (SELECT COUNT(*) FROM @result) - @waits, N' of ',
            (SELECT COUNT(*) FROM @groups AS g2 WHERE g2.TemplateId = @tid), N' tables have the new views. Kept the previous definitions, readers held them longer than ', @ddlWait,
            N' ms (error ', @waitNo, N'): ',
            STUFF((SELECT TOP (8) N', rpt.' + w.ViewName FROM @waiting AS w ORDER BY w.No FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), 1, 2, N''),
            CASE WHEN @waits > 8 THEN CONCAT(N' and ', @waits - 8, N' more') END, N'. The next run goes on with these; run it again.',
            CASE WHEN @clash IS NOT NULL THEN CONCAT(N' Another name collides too: rpt.', @clash, N'.') WHEN @failure IS NOT NULL THEN N' ' + @failure END), 2048);
        UPDATE x SET Action = N'Blocked', Warning = LEFT(@message, 2000) FROM @result AS x WHERE x.ViewName IN (SELECT w.ViewName FROM @waiting AS w);
        IF @Nested = 1
        BEGIN
            SELECT @ErrorNumber = 50424, @ErrorMessage = @message,
                   @ResultJson = COALESCE((SELECT ViewName, Action, Warning FROM @result WHERE Action <> N'Blocked' FOR JSON PATH, INCLUDE_NULL_VALUES), N'[]');
            RETURN;
        END;
        SELECT ViewName, Action, Warning FROM @result ORDER BY ViewName;
        THROW 50424, @message, 1;
    END

    IF @clash IS NOT NULL
        SET @message = CONCAT(
            N'rpt.usp_GenerateStableViews: the stable view name rpt.', @clash, N' collides with another view (', @clashWho,
            N'). Change the template, sheet or table code so that they differ by more than punctuation, case or a _v<N> suffix.');

    IF @Nested = 1
    BEGIN
        SET @ResultJson = (SELECT ViewName, Action, Warning FROM @result FOR JSON PATH, INCLUDE_NULL_VALUES);
        SELECT @ErrorNumber = CASE WHEN @clash IS NOT NULL THEN 50409 WHEN @failure IS NOT NULL THEN 50422 END,
               @ErrorMessage = CASE WHEN @clash IS NOT NULL THEN @message ELSE @failure END;
        RETURN;
    END

    -- The rows first, the error behind them, as above.
    IF @clash IS NOT NULL OR @failure IS NOT NULL
        SELECT ViewName, Action, Warning FROM @result ORDER BY ViewName;
    IF @clash IS NOT NULL
        THROW 50409, @message, 1;

    IF @failure IS NOT NULL
        THROW 50422, @failure, 1;

    SELECT ViewName, Action, Warning FROM @result ORDER BY ViewName;
END;
GO

-- ✎ P-1130-HSE400-PROJ (людина 30.11: «представлення в SSRS мають мати поле проект»): КОЖНА вʼюха rpt.* має поле проєкту.
-- Звʼязані з проєктом (документи, періоди, комірки, результати) — `ProjectId`/`ProjectCode` (стабільні вʼюхи таблиць — `_ProjectId`/
-- `_ProjectCode`, int/nvarchar(64) NOT NULL; префікс `_` - службові колонки згенерованих вʼюх, а імена статичних - контракт D-53).
-- Довідкові вʼюхи (колонки в кінці, типи ті самі, NULL-able):
--   * v_TemplateColumn — РЯДОК НА ПРОЄКТ, до якого привʼязано версію шаблону (doc.ProjectTemplate,
--     doc.ProjectTemplateVersion); NULL — версія без проєкту (один рядок);
--   * v_MethodologyVersion / v_MethodologyOutput — рядок на проєкт, чиї шаблони мають активну привʼязку методології до таблиці
--     (cfg.CalculationBinding); NULL — методологія без привʼязки; ⚠ рядків стає більше, ніж версій (звіт групує за версією);
--   * v_Permit*, v_RegistryEntry, v_Unit — СПІЛЬНІ каталоги: звʼязку запису з проєктом у схемі немає, тож завжди NULL.
-- Звіт з фільтром за проєктом додає `OR ProjectId IS NULL`. Сторож: ReportDefinitionTests.Кожна_вʼюха_rpt_має_поле_проєкту.
-- ══ PERMUSE: стабільні вʼюхи ДАНИХ ДОЗВОЛІВ для SSRS ═══════════════════════════
-- Дозвіл звʼязується з даними документів ЗНАЧЕННЯМ (поле шапки чи колонка Lookup → довідник дозволів). SSRS поєднує
-- «факт» (стабільна вʼюха таблиці документа, колонка `<Код>_Id`) з «лімітом» (вʼюхи нижче) за ідентифікатором дозволу,
-- НАЕ та речовини: ON a.<Дозвіл>_Id = s.PermitId AND a.<НАЕ>_Id = s.NaeId AND a.<Речовина>_Id = s.SubstanceId.
-- Ідентифікатори вʼюх — це Id записів довідників (ті самі, що `ValueRegistryEntryId` комірок і `<Код>_Id`).
--   rpt.v_Permit                  — шапка дозволу (один рядок на дозвіл будь-якого опублікованого типу);
--   rpt.v_PermitAirSource         — рядки таблиці з роллю air.sources будь-якого опублікованого типу (джерело/НАЕ дозволу; Region/Area — код запису довідника або текст,
--                                    RegionId/AreaId — Id запису (вид поля Registry/List), NULL для Text);
--   rpt.v_PermitAirSourceSubstance — рядки таблиці з роллю air.sourceSubstances (ліміт речовини по НАЕ дозволу).
-- ⚠ Лише живі (не видалені логічно) записи; чернетки дозволів теж віддаються — відсіює звіт за `IsActive`/датами.
-- ⚠ `ValidTo` — ПЕРШИЙ НЕчинний день (півінтервал [ValidFrom, ValidTo)), як у застосунку.
-- ⛔ integ-permit-field-roles (людина 21.12): таблиця й поле — за РОЛЛЮ (`SystemRole`), дозвіл-батько — за відношенням
-- композиції, а не за кодом: код задає тип. Склад, імена й порядок колонок вʼюх не змінено (їх читають звіти SSRS).
CREATE OR ALTER VIEW rpt.v_Permit
AS
SELECT e.Id AS PermitId, pt.Code AS TypeCode, e.Code AS EntryCode,
       COALESCE(h.PermitNumber, e.Code) AS PermitNumber, h.Location, h.IssueDate,
       e.ValidFrom, e.ValidTo, h.ActualEnd, e.IsActive,
       h.Form300, h.Form301, h.Form302, h.Tox, CAST(NULL AS int) AS ProjectId, CAST(NULL AS nvarchar(64)) AS ProjectCode
  FROM cfg.PermitTypeDef AS pt
  JOIN dic.RegistryEntry AS e ON e.RegistryDefId = pt.HeaderRegistryDefId AND e.IsDeleted = 0
 OUTER APPLY (SELECT MAX(CASE WHEN f.SystemRole = N'permit.number' THEN v.ValueString END) AS PermitNumber,
                     MAX(CASE WHEN f.SystemRole = N'permit.location' THEN v.ValueString END) AS Location,
                     CAST(MAX(CASE WHEN f.SystemRole = N'permit.issueDate' THEN v.ValueDate END) AS date) AS IssueDate,
                     CAST(MAX(CASE WHEN f.SystemRole = N'permit.actualEnd' THEN v.ValueDate END) AS date) AS ActualEnd,
                     CAST(MAX(CASE WHEN f.SystemRole = N'report.form300' THEN CAST(v.ValueBool AS tinyint) END) AS bit) AS Form300,
                     CAST(MAX(CASE WHEN f.SystemRole = N'report.form301' THEN CAST(v.ValueBool AS tinyint) END) AS bit) AS Form301,
                     CAST(MAX(CASE WHEN f.SystemRole = N'report.form302' THEN CAST(v.ValueBool AS tinyint) END) AS bit) AS Form302,
                     CAST(MAX(CASE WHEN f.SystemRole = N'report.tox' THEN CAST(v.ValueBool AS tinyint) END) AS bit) AS Tox
                FROM dic.RegistryValue AS v
                JOIN cfg.RegistryFieldDef AS f ON f.Id = v.RegistryFieldDefId
               WHERE v.RegistryEntryId = e.Id) AS h
 WHERE pt.Status = 1;   -- Published
GO

-- ══ CALC-PI PR-2a: вікна дії дозволів за прапорцем (integ-calc-pi-2, DESIGN §4; legacy `Report_Air_Flarings_30X_Period`) ══
-- `rpt.fn_PermitWindows(@PermitTypeCode, @FlagField)` — ЗАГАЛЬНА для будь-якого Bool-поля шапки опублікованого типу дозволу
-- (будь-який прапорець звітної форми чи нове поле адміністратора): жодного імені прапорця в тексті функції.
-- Вікно дозволу з прапорцем = 1: [ValidFrom, COALESCE(фактичне закінчення + 1 день, ValidTo)) — півінтервал, як у застосунку
-- (`ValidTo` — перший НЕчинний день; NULL — без кінця); обрізається стартом НАСТУПНОГО дозволу з тим самим прапорцем
-- (порядок: COALESCE(дата видачі, ValidFrom), ValidFrom — як legacy `LEAD(StartDate) OVER (ORDER BY ISNULL(Issue_Date, …), …)`),
-- якщо той стартує всередині вікна. Решта часової осі — вікна `IsUnknown = 1`, `PermitLabel = 'Unknown permit'`, тож будь-яка
-- дата потрапляє рівно в одне вікно (за непересічних після обрізання дозволів).
-- ⚠ Відмінності від legacy (свідомі): (1) без меж року — вісь [0001-01-01, 9999-12-31), звіт обрізає своїм періодом;
-- (2) діра шукається за наростаючим МАКСИМУМОМ кінця, а не LAG попереднього (legacy давав хибну діру, коли довге вікно
-- накриває коротке); (3) лише живі (IsDeleted = 0) і активні (IsActive = 1) записи з відомим ValidFrom (legacy теж
-- відкидав дозвіл без Start_Date).
-- Права: SELECT для облікового запису служби (`ServiceAccountGrants.TableFunctions`).
CREATE OR ALTER FUNCTION rpt.fn_PermitWindows (@PermitTypeCode nvarchar(64), @FlagField nvarchar(128))
RETURNS TABLE
AS
RETURN
WITH flagged AS (
    SELECT e.Id AS PermitId,
           COALESCE(pn.ValueString, e.Code) AS PermitNumber,
           e.ValidFrom AS StartDate,
           CASE WHEN ae.ValueDate IS NOT NULL
                THEN CASE WHEN CAST(ae.ValueDate AS date) < '9999-12-31'
                          THEN DATEADD(DAY, 1, CAST(ae.ValueDate AS date)) ELSE CAST('9999-12-31' AS date) END
                ELSE COALESCE(e.ValidTo, CAST('9999-12-31' AS date))
           END AS EndRaw,
           COALESCE(CAST(isd.ValueDate AS date), e.ValidFrom) AS OrderDate
      FROM cfg.PermitTypeDef AS pt
      JOIN cfg.RegistryFieldDef AS ff
        ON ff.RegistryDefId = pt.HeaderRegistryDefId AND ff.Code = @FlagField AND ff.DataType = 3   -- Bool
      JOIN dic.RegistryEntry AS e
        ON e.RegistryDefId = pt.HeaderRegistryDefId AND e.IsDeleted = 0 AND e.IsActive = 1 AND e.ValidFrom IS NOT NULL
      JOIN dic.RegistryValue AS fv
        ON fv.RegistryEntryId = e.Id AND fv.RegistryFieldDefId = ff.Id AND fv.ValueBool = 1
      OUTER APPLY (SELECT MAX(v.ValueString) AS ValueString
                     FROM dic.RegistryValue AS v
                     JOIN cfg.RegistryFieldDef AS f ON f.Id = v.RegistryFieldDefId AND f.SystemRole = N'permit.number'
                    WHERE v.RegistryEntryId = e.Id) AS pn
      OUTER APPLY (SELECT MAX(v.ValueDate) AS ValueDate
                     FROM dic.RegistryValue AS v
                     JOIN cfg.RegistryFieldDef AS f ON f.Id = v.RegistryFieldDefId AND f.SystemRole = N'permit.actualEnd'
                    WHERE v.RegistryEntryId = e.Id) AS ae
      OUTER APPLY (SELECT MAX(v.ValueDate) AS ValueDate
                     FROM dic.RegistryValue AS v
                     JOIN cfg.RegistryFieldDef AS f ON f.Id = v.RegistryFieldDefId AND f.SystemRole = N'permit.issueDate'
                    WHERE v.RegistryEntryId = e.Id) AS isd
     WHERE pt.Code = @PermitTypeCode AND pt.Status = 1   -- Published
),
ordered AS (
    SELECT f.PermitId, f.PermitNumber, f.StartDate, f.EndRaw,
           LEAD(f.StartDate) OVER (ORDER BY f.OrderDate, f.StartDate, f.PermitId) AS NextStart
      FROM flagged AS f
),
windows AS (
    SELECT o.PermitId, o.PermitNumber, o.StartDate,
           CASE WHEN o.NextStart > o.StartDate AND o.NextStart < o.EndRaw THEN o.NextStart ELSE o.EndRaw END AS EndDate
      FROM ordered AS o
),
valid AS (
    SELECT w.PermitId, w.PermitNumber, w.StartDate, w.EndDate,
           MAX(w.EndDate) OVER (ORDER BY w.StartDate, w.PermitId ROWS BETWEEN UNBOUNDED PRECEDING AND 1 PRECEDING) AS PrevMaxEnd
      FROM windows AS w
     WHERE w.StartDate < w.EndDate
)
SELECT v.PermitId, v.PermitNumber, v.StartDate AS ValidFrom, v.EndDate AS ValidTo, CAST(0 AS bit) AS IsUnknown,
       v.PermitNumber AS PermitLabel, CAST(NULL AS int) AS ProjectId, CAST(NULL AS nvarchar(64)) AS ProjectCode
  FROM valid AS v
UNION ALL
SELECT NULL, NULL, COALESCE(v.PrevMaxEnd, CAST('0001-01-01' AS date)), v.StartDate, CAST(1 AS bit),
       N'Unknown permit', NULL, NULL
  FROM valid AS v
 WHERE COALESCE(v.PrevMaxEnd, CAST('0001-01-01' AS date)) < v.StartDate
UNION ALL
SELECT NULL, NULL, COALESCE(MAX(v.EndDate), CAST('0001-01-01' AS date)), CAST('9999-12-31' AS date), CAST(1 AS bit),
       N'Unknown permit', NULL, NULL
  FROM valid AS v
HAVING COALESCE(MAX(v.EndDate), CAST('0001-01-01' AS date)) < CAST('9999-12-31' AS date);
GO

CREATE OR ALTER VIEW rpt.v_PermitAirSource
AS
SELECT r.Id AS SourceId, a.PermitId, a.NaeId, nc.NaeCode,
       COALESCE(a.Region, re.Code) AS Region, COALESCE(a.Area, ae.Code) AS Area,
       a.SiteLabel, a.ProductionCode, a.SourceName,
       a.Quantity, a.HoursPerYear, a.PointName, a.SourceType, a.Height, a.Diameter, a.Velocity, a.Volume, a.Temperature,
       a.X1, a.Y1, a.X2, a.Y2,
       a.RegionId, a.AreaId, CAST(NULL AS int) AS ProjectId, CAST(NULL AS nvarchar(64)) AS ProjectCode
  FROM cfg.PermitTypeDef AS pt
  JOIN cfg.PermitTypeTable AS ptt ON ptt.PermitTypeDefId = pt.Id AND ptt.SystemRole = N'air.sources'
  JOIN dic.RegistryEntry AS r ON r.RegistryDefId = ptt.RegistryDefId AND r.IsDeleted = 0
 OUTER APPLY (SELECT MAX(CASE WHEN f.RelationKind = 1 THEN v.ValueRefEntryId END) AS PermitId,
                     MAX(CASE WHEN f.SystemRole = N'air.nae' THEN v.ValueRefEntryId END) AS NaeId,
                     MAX(CASE WHEN f.SystemRole = N'air.region' THEN v.ValueString END) AS Region,
                     MAX(CASE WHEN f.SystemRole = N'air.area' THEN v.ValueString END) AS Area,
                     MAX(CASE WHEN f.SystemRole = N'air.region' THEN v.ValueRefEntryId END) AS RegionId,
                     MAX(CASE WHEN f.SystemRole = N'air.area' THEN v.ValueRefEntryId END) AS AreaId,
                     MAX(CASE WHEN f.SystemRole = N'air.siteLabel' THEN v.ValueString END) AS SiteLabel,
                     MAX(CASE WHEN f.SystemRole = N'air.productionCode' THEN v.ValueString END) AS ProductionCode,
                     MAX(CASE WHEN f.SystemRole = N'air.sourceName' THEN v.ValueString END) AS SourceName,
                     MAX(CASE WHEN f.SystemRole = N'air.quantity' THEN v.ValueNumeric END) AS Quantity,
                     MAX(CASE WHEN f.SystemRole = N'air.hoursPerYear' THEN v.ValueNumeric END) AS HoursPerYear,
                     MAX(CASE WHEN f.SystemRole = N'air.pointName' THEN v.ValueString END) AS PointName,
                     MAX(CASE WHEN f.SystemRole = N'air.sourceType' THEN v.ValueString END) AS SourceType,
                     MAX(CASE WHEN f.SystemRole = N'air.height' THEN v.ValueNumeric END) AS Height,
                     MAX(CASE WHEN f.SystemRole = N'air.diameter' THEN v.ValueNumeric END) AS Diameter,
                     MAX(CASE WHEN f.SystemRole = N'air.velocity' THEN v.ValueNumeric END) AS Velocity,
                     MAX(CASE WHEN f.SystemRole = N'air.volume' THEN v.ValueNumeric END) AS Volume,
                     MAX(CASE WHEN f.SystemRole = N'air.temperature' THEN v.ValueNumeric END) AS Temperature,
                     MAX(CASE WHEN f.SystemRole = N'air.x1' THEN v.ValueNumeric END) AS X1,
                     MAX(CASE WHEN f.SystemRole = N'air.y1' THEN v.ValueNumeric END) AS Y1,
                     MAX(CASE WHEN f.SystemRole = N'air.x2' THEN v.ValueNumeric END) AS X2,
                     MAX(CASE WHEN f.SystemRole = N'air.y2' THEN v.ValueNumeric END) AS Y2
                FROM dic.RegistryValue AS v
                JOIN cfg.RegistryFieldDef AS f ON f.Id = v.RegistryFieldDefId
               WHERE v.RegistryEntryId = r.Id) AS a
 OUTER APPLY (SELECT MAX(nv.ValueString) AS NaeCode
                FROM dic.RegistryValue AS nv
                JOIN cfg.RegistryFieldDef AS nf ON nf.Id = nv.RegistryFieldDefId AND nf.SystemRole = N'nae.code'
               WHERE nv.RegistryEntryId = a.NaeId) AS nc
  LEFT JOIN dic.RegistryEntry AS re ON re.Id = a.RegionId
  LEFT JOIN dic.RegistryEntry AS ae ON ae.Id = a.AreaId
 WHERE pt.Status = 1;
GO

CREATE OR ALTER VIEW rpt.v_PermitAirSourceSubstance
AS
SELECT r.Id AS SourceSubstanceId, a.PermitId, a.SourceId, s.NaeId, s.NaeCode, a.SubstanceId, sc.SubstanceCode,
       a.GramsPerSecond, a.MgPerNm3, a.TonsPerYear, CAST(NULL AS int) AS ProjectId, CAST(NULL AS nvarchar(64)) AS ProjectCode
  FROM cfg.PermitTypeDef AS pt
  JOIN cfg.PermitTypeTable AS ptt ON ptt.PermitTypeDefId = pt.Id AND ptt.SystemRole = N'air.sourceSubstances'
  JOIN dic.RegistryEntry AS r ON r.RegistryDefId = ptt.RegistryDefId AND r.IsDeleted = 0
 OUTER APPLY (SELECT MAX(CASE WHEN f.RelationKind = 1 THEN v.ValueRefEntryId END) AS PermitId,
                     MAX(CASE WHEN f.SystemRole = N'air.source' THEN v.ValueRefEntryId END) AS SourceId,
                     MAX(CASE WHEN f.SystemRole = N'air.substance' THEN v.ValueRefEntryId END) AS SubstanceId,
                     MAX(CASE WHEN f.SystemRole = N'air.gramsPerSecond' THEN v.ValueNumeric END) AS GramsPerSecond,
                     MAX(CASE WHEN f.SystemRole = N'air.mgPerNm3' THEN v.ValueNumeric END) AS MgPerNm3,
                     MAX(CASE WHEN f.SystemRole = N'air.tonsPerYear' THEN v.ValueNumeric END) AS TonsPerYear
                FROM dic.RegistryValue AS v
                JOIN cfg.RegistryFieldDef AS f ON f.Id = v.RegistryFieldDefId
               WHERE v.RegistryEntryId = r.Id) AS a
  LEFT JOIN rpt.v_PermitAirSource AS s ON s.SourceId = a.SourceId
 OUTER APPLY (SELECT MAX(COALESCE(sv.ValueString, CONVERT(nvarchar(64), sv.ValueNumeric))) AS SubstanceCode
                FROM dic.RegistryValue AS sv
                JOIN cfg.RegistryFieldDef AS sf ON sf.Id = sv.RegistryFieldDefId AND sf.SystemRole = N'substance.code'
               WHERE sv.RegistryEntryId = a.SubstanceId) AS sc
 WHERE pt.Status = 1;
GO

-- F161: the number of a permit as people write it: the field with the role permit.number, whatever its code is. As in rpt.v_Permit, it is that of today.
-- For a view that asks beside each of its rows, so by the key: left to choose, the server read the values of all entries for each row.
CREATE OR ALTER FUNCTION rpt.fn_PermitNumbers (@EntryId int)
RETURNS TABLE
AS
RETURN
    SELECT v.ValueString AS PermitNumber
      FROM dic.RegistryValue AS v WITH (FORCESEEK (UQ_RegistryValue (RegistryEntryId)))
      JOIN cfg.RegistryFieldDef AS f WITH (FORCESEEK) ON f.Id = v.RegistryFieldDefId AND f.SystemRole = N'permit.number'
     WHERE v.RegistryEntryId = @EntryId AND v.ValueString IS NOT NULL;
GO
-- One number for a permit: the greatest. The views of results take it from rpt.fn_PermitNumbers by a TOP, so that the server doesn't group the numbers of all permits.
-- No hint here: the views of cells ask for many cells, and the server may read the numbers of all permits once.
CREATE OR ALTER FUNCTION rpt.fn_PermitNumber (@EntryId int)
RETURNS TABLE
AS
RETURN
    SELECT MAX(v.ValueString) AS PermitNumber
      FROM dic.RegistryValue AS v
      JOIN cfg.RegistryFieldDef AS f ON f.Id = v.RegistryFieldDefId AND f.SystemRole = N'permit.number'
     WHERE v.RegistryEntryId = @EntryId AND v.ValueString IS NOT NULL;
GO

-- F222: the table under which the permit changes of a document lie now. They belong to the document and not to a month: when a template is moved from a month
-- on, the changes go to the new version for all months, and the earlier months stay on the version they were filled with. The same sheet and table
-- by code; where a move gave the permit column or its table another code: rpt.fn_PermitColumnNow. NULL - the version of today has no such table.
-- TOP (1): the codes are unique, but across the two tables the server does not see it and counted the rows to be sure.
-- @ResultId: a view that asks beside each of its results gives the result (rpt.v_CalculationResult says why), others any number but 0.
CREATE OR ALTER FUNCTION rpt.fn_TableNowOfResult (
    @NowVersionId int, @VersionId int, @TableDefId int, @SheetCode nvarchar(64), @TableCode nvarchar(64), @ResultId bigint)
RETURNS TABLE
AS
RETURN
SELECT CASE WHEN @NowVersionId = @VersionId THEN @TableDefId
            ELSE (SELECT TOP (1) t.Id FROM cfg.SheetDef AS s JOIN cfg.TableDef AS t ON t.SheetDefId = s.Id AND t.Code = @TableCode
                   WHERE s.TemplateVersionId = @NowVersionId AND s.Code = @SheetCode AND @ResultId <> 0) END AS TableDefId;
GO
CREATE OR ALTER FUNCTION rpt.fn_TableNow (@NowVersionId int, @VersionId int, @TableDefId int, @SheetCode nvarchar(64), @TableCode nvarchar(64))
RETURNS TABLE
AS
RETURN
SELECT n.TableDefId FROM rpt.fn_TableNowOfResult(@NowVersionId, @VersionId, @TableDefId, @SheetCode, @TableCode, 1) AS n;
GO

-- F10, B12: a move that gives a permit column or its table another code takes the permit changes along to the new code, for all months. So a month on an
-- earlier version finds them only by the renames the moves of the project kept (cfg.ColumnRename), as the application does (LineageByMoves): from the
-- version of today back, between two versions a kept pair first, then the same code unless a pair gave it to another column. A line for each permit
-- column under a code such a pair names, in every version the project stands on; NowColumnDefId NULL: the version of today has no such column, even when
-- its code is there. ⚠ An obsolete global pair counts only where the code itself leads nowhere.
-- A table filled once per query, on purpose, as rpt.fn_HiddenRows: without renames, or without changes of permits, it is empty.
CREATE OR ALTER FUNCTION rpt.fn_PermitColumnsNow ()
RETURNS @now TABLE (ProjectId int NOT NULL, ColumnDefId int NOT NULL, NowTableDefId int NULL, NowColumnDefId int NULL,
                    INDEX IX_PermitColumnsNow UNIQUE CLUSTERED (ProjectId, ColumnDefId))
AS
BEGIN
    IF NOT EXISTS (SELECT 1 FROM cfg.ColumnRename) OR NOT EXISTS (SELECT 1 FROM doc.PermitSegment)
        RETURN;

    -- The pairs, each both ways.
    DECLARE @pair TABLE (ProjectId int NOT NULL, OneId int NOT NULL, OtherId int NOT NULL, TemplateId int NOT NULL, OneVersionId int NOT NULL, OtherVersionId int NOT NULL,
                         PRIMARY KEY (ProjectId, OneId, OtherId));
    INSERT INTO @pair (ProjectId, OneId, OtherId, TemplateId, OneVersionId, OtherVersionId)
    SELECT DISTINCT o.ProjectId, y.OneId, y.OtherId, vf.TemplateId, y.OneVersionId, y.OtherVersionId
      FROM cfg.ColumnRename AS r
      JOIN cfg.ColumnDef AS cf ON cf.Id = r.FromColumnDefId AND cf.DataType = 5
      JOIN cfg.ColumnDef AS ct ON ct.Id = r.ToColumnDefId AND ct.DataType = 5
      JOIN cfg.TableDef AS tf ON tf.Id = cf.TableDefId
      JOIN cfg.TableDef AS tt ON tt.Id = ct.TableDefId
      JOIN cfg.SheetDef AS sf ON sf.Id = tf.SheetDefId
      JOIN cfg.SheetDef AS st ON st.Id = tt.SheetDefId
      JOIN cfg.TemplateVersion AS vf ON vf.Id = sf.TemplateVersionId
      JOIN cfg.TemplateVersion AS vt ON vt.Id = st.TemplateVersionId AND vt.TemplateId = vf.TemplateId AND vt.Id <> vf.Id
     CROSS APPLY (SELECT b.ProjectId FROM cfg.ColumnRenameProject AS b WHERE b.FromColumnDefId = r.FromColumnDefId AND b.ToColumnDefId = r.ToColumnDefId
                  UNION
                  SELECT a.ProjectId
                    FROM doc.ProjectTemplateVersion AS a
                    JOIN doc.ProjectTemplateVersion AS b ON b.ProjectId = a.ProjectId AND b.TemplateVersionId = vt.Id
                   WHERE r.IsLegacyGlobal = 1 AND a.TemplateVersionId = vf.Id
                     AND NOT EXISTS (SELECT 1 FROM cfg.SheetDef AS s
                                       JOIN cfg.TableDef AS t ON t.SheetDefId = s.Id AND t.Code = tf.Code
                                       JOIN cfg.ColumnDef AS c ON c.TableDefId = t.Id AND c.Code = cf.Code AND c.IsDeleted = 0
                                      WHERE s.TemplateVersionId = vt.Id AND s.Code = sf.Code)) AS o
     CROSS APPLY (VALUES (cf.Id, ct.Id, vf.Id, vt.Id), (ct.Id, cf.Id, vt.Id, vf.Id)) AS y (OneId, OtherId, OneVersionId, OtherVersionId);
    IF NOT EXISTS (SELECT 1 FROM @pair)
        RETURN;

    -- The versions the project stands on. Step: 0 - not looked at, 1 - the one in hand, 2 - done; that of today is where the way begins.
    DECLARE @version TABLE (ProjectId int NOT NULL, VersionId int NOT NULL, TemplateId int NOT NULL, IsNow bit NOT NULL, Step tinyint NOT NULL, PRIMARY KEY (ProjectId, VersionId));
    INSERT INTO @version (ProjectId, VersionId, TemplateId, IsNow, Step)
    SELECT q.ProjectId, v.Id, q.TemplateId, CASE WHEN v.Id = n.VersionId THEN 1 ELSE 0 END, CASE WHEN v.Id = n.VersionId THEN 2 ELSE 0 END
      FROM (SELECT DISTINCT ProjectId, TemplateId FROM @pair) AS q
      JOIN doc.Project AS p ON p.Id = q.ProjectId
      LEFT JOIN doc.ProjectTemplate AS pt ON pt.ProjectId = q.ProjectId AND pt.TemplateId = q.TemplateId
     CROSS APPLY (SELECT COALESCE(pt.CurrentTemplateVersionId, p.TemplateVersionId) AS VersionId) AS n
      JOIN cfg.TemplateVersion AS v ON v.TemplateId = q.TemplateId
     WHERE v.Id = n.VersionId
        OR EXISTS (SELECT 1 FROM doc.ProjectTemplateVersion AS x WHERE x.ProjectId = q.ProjectId AND x.TemplateVersionId = v.Id)
        OR EXISTS (SELECT 1 FROM @pair AS x WHERE x.ProjectId = q.ProjectId AND x.OneVersionId = v.Id);

    -- The columns under the codes the pairs name, in these versions; NowId - the column of today, when it is found.
    DECLARE @node TABLE (ProjectId int NOT NULL, ColumnDefId int NOT NULL, VersionId int NOT NULL, TableDefId int NOT NULL,
                         SheetCode nvarchar(64) NOT NULL, TableCode nvarchar(64) NOT NULL, ColumnCode nvarchar(64) NOT NULL, NowId int NULL,
                         PRIMARY KEY (ProjectId, ColumnDefId));
    INSERT INTO @node (ProjectId, ColumnDefId, VersionId, TableDefId, SheetCode, TableCode, ColumnCode, NowId)
    SELECT v.ProjectId, c.Id, v.VersionId, t.Id, k.SheetCode, k.TableCode, k.ColumnCode, CASE WHEN v.IsNow = 1 THEN c.Id END
      FROM (SELECT DISTINCT q.ProjectId, q.TemplateId, s.Code AS SheetCode, t.Code AS TableCode, c.Code AS ColumnCode
              FROM @pair AS q
              JOIN cfg.ColumnDef AS c ON c.Id = q.OneId
              JOIN cfg.TableDef AS t ON t.Id = c.TableDefId
              JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId) AS k
      JOIN @version AS v ON v.ProjectId = k.ProjectId AND v.TemplateId = k.TemplateId
      JOIN cfg.SheetDef AS s ON s.TemplateVersionId = v.VersionId AND s.Code = k.SheetCode
      JOIN cfg.TableDef AS t ON t.SheetDefId = s.Id AND t.Code = k.TableCode
      JOIN cfg.ColumnDef AS c ON c.TableDefId = t.Id AND c.Code = k.ColumnCode AND c.IsDeleted = 0 AND c.DataType = 5;

    -- Each round finds a column or finishes a version, so there are never more rounds than versions and steps between them.
    WHILE 1 = 1
    BEGIN
        UPDATE n SET NowId = f.NowId
          FROM @node AS n
          JOIN @pair AS q ON q.ProjectId = n.ProjectId AND q.OneId = n.ColumnDefId
          JOIN @node AS f ON f.ProjectId = q.ProjectId AND f.ColumnDefId = q.OtherId AND f.NowId IS NOT NULL
         WHERE n.NowId IS NULL
           AND NOT EXISTS (SELECT 1 FROM @node AS o WHERE o.ProjectId = n.ProjectId AND o.VersionId = n.VersionId AND o.NowId = f.NowId);
        IF @@ROWCOUNT > 0
            CONTINUE;

        UPDATE v SET Step = 1
          FROM @version AS v
         WHERE v.Step = 0 AND NOT EXISTS (SELECT 1 FROM @version AS w WHERE w.ProjectId = v.ProjectId AND w.TemplateId = v.TemplateId AND w.Step = 0 AND w.VersionId > v.VersionId);
        IF @@ROWCOUNT = 0
            BREAK;

        -- f: the found column in the version next to this one, the newer side first; its code counts, unless a pair says it is another column there.
        UPDATE n SET NowId = g.NowId
          FROM @node AS n
          JOIN @version AS v ON v.ProjectId = n.ProjectId AND v.VersionId = n.VersionId AND v.Step = 1
         CROSS APPLY (SELECT TOP (1) f.NowId
                        FROM @node AS f
                        JOIN @version AS w ON w.ProjectId = f.ProjectId AND w.VersionId = f.VersionId AND w.TemplateId = v.TemplateId
                       WHERE f.ProjectId = n.ProjectId AND f.NowId IS NOT NULL
                         AND f.SheetCode = n.SheetCode AND f.TableCode = n.TableCode AND f.ColumnCode = n.ColumnCode
                         AND NOT EXISTS (SELECT 1 FROM @node AS h
                                          WHERE h.ProjectId = f.ProjectId AND h.NowId = f.NowId
                                            AND (h.VersionId = n.VersionId
                                                 OR (h.VersionId > n.VersionId AND h.VersionId < f.VersionId)
                                                 OR (h.VersionId < n.VersionId AND h.VersionId > f.VersionId)))
                         AND NOT EXISTS (SELECT 1 FROM @pair AS q
                                          WHERE q.ProjectId = n.ProjectId AND q.OneId = n.ColumnDefId AND q.OtherVersionId = f.VersionId AND q.OtherId <> f.ColumnDefId)
                       ORDER BY CASE WHEN f.VersionId > n.VersionId THEN 0 ELSE 1 END, ABS(f.VersionId - n.VersionId), f.ColumnDefId) AS g
         WHERE n.NowId IS NULL;
        UPDATE @version SET Step = 2 WHERE Step = 1;
    END

    INSERT INTO @now (ProjectId, ColumnDefId, NowTableDefId, NowColumnDefId)
    SELECT n.ProjectId, n.ColumnDefId, f.TableDefId, f.ColumnDefId
      FROM @node AS n
      JOIN @version AS v ON v.ProjectId = n.ProjectId AND v.VersionId = n.VersionId AND v.IsNow = 0
      LEFT JOIN @node AS f ON f.ProjectId = n.ProjectId AND f.ColumnDefId = n.NowId;
    RETURN;
END;
GO

-- The table and the column under which the changes of one permit column lie now. @NowTableDefId - rpt.fn_TableNow.
CREATE OR ALTER FUNCTION rpt.fn_PermitColumnNow (@ProjectId int, @TableDefId int, @NowTableDefId int, @ColumnDefId int, @Code nvarchar(64))
RETURNS TABLE
AS
RETURN
SELECT CASE WHEN k.ColumnDefId IS NOT NULL THEN k.NowTableDefId ELSE @NowTableDefId END AS TableDefId,
       CASE WHEN k.ColumnDefId IS NOT NULL THEN k.NowColumnDefId
            WHEN @NowTableDefId = @TableDefId THEN @ColumnDefId
            ELSE (SELECT n.Id FROM cfg.ColumnDef AS n WHERE n.TableDefId = @NowTableDefId AND n.Code = @Code) END AS Id
  FROM (VALUES (1)) AS o (One)
  LEFT JOIN rpt.fn_PermitColumnsNow() AS k ON k.ProjectId = @ProjectId AND k.ColumnDefId = @ColumnDefId;
GO

-- F171: rpt.v_DocumentNumbersByPermit adds the numbers of template formulas (type 6) to the rule below; they are divided only
-- by the parts a person entered, while those give the number (F200, PartState). A number common to the year stands once here too, under the month that
-- owns it. ColumnKind and ColumnMonth as in rpt.v_DocumentCells: months, what is made of them and the rest are not added together. Results of methodologies are not cells: rpt.v_CalculationResult has their permit.
-- ══ (j5) rpt.v_DocumentCellsByPermit — числові комірки ЗА ДОЗВОЛОМ-ВЛАСНИКОМ (функція (j), людина 08.11) ═════════════════
-- Сирі дані для SSRS «факт за дозволом»: рядок вʼюхи = (комірка, дозвіл, якому зараховано її значення). Без агрегацій.
-- Лише числові (Int=1, Decimal=2) непорожні комірки таблиць, що мають колонку дозволу рядка (Lookup на опублікований тип
-- дозволу `cfg.PermitTypeDef.HeaderRegistryDefId` або групу `cfg.PermitGroup`, як `IPermitRegistryIndex`), або — коли такої
-- колонки немає — поле дозволу в шапці документа.
--   * Місяць ПОДІЛЕНО (усі частини місяця мають значення в `doc.CellPermitPart`) → рядок на частину: PermitId частини,
--     IsPart = 1, PartNo, DayFrom/DayTo, ValueNumeric частини. Частини ЗАМІНЮЮТЬ комірку (у комірці — їхня сума).
--   * Інакше → один рядок зі значенням комірки і дозволом, чинним в ОСТАННІЙ день місяця (колонка місяця: рік періоду +
--     `MonthNumber`; інша колонка: кінець періоду `doc.Period.PeriodEnd`): найпізніший `doc.PermitSegment` із
--     ValidFrom <= цього дня, інакше базовий дозвіл (значення комірки дозволу / поля шапки). Обчислені комірки не діляться
--     ніколи — так само дозвіл останнього дня.
-- Гарантія: SUM(ValueNumeric) у межах комірки = значення комірки (поділена — сума частин), без подвоєння.
-- Одиниця поділу — як у застосунку (`SaveCellSplitsHandler`, C-10): рік із PeriodKey комірки, місяць — MonthNumber колонки;
-- колонка без місяця — сам період комірки (ключ частин — PeriodKey). За Q-17 (@MonthRouting) місячні комірки лежать в екземплярі свого місяця: адреса частин і історії — логічна
-- (документ, таблиця, копія аркуша, RowKey), тож базовий дозвіл шукається спершу в тому самому рядку, далі — у рядку з тим
-- самим RowKey в інших екземплярах того ж року (найпізніший період).
-- ✎ R-1 (D-498): гаряча гілка UNION ALL архівна (`arc.*`), колонка `IsArchived` останньою; архівна гілка — дослівно гаряча
-- із заміною `doc.CellValue`/`doc.TableRow`/`doc.TableInstance`/`doc.CellPermitPart` на `arc.*` (сторож
-- ReportArchiveBranchTests). Status — колонка, як у rpt.v_DocumentCells. PermitSource: 'row' | 'header'.
CREATE OR ALTER VIEW rpt.v_DocumentNumbersByPermit
AS
SELECT p.Id AS ProjectId, p.Code AS ProjectCode,
       d.Id AS DocumentId, d.BusinessKey AS DocumentKey,
       cv.PeriodKey,
       sd.Code AS SheetCode, CAST(COALESCE(dsh.CopyOrdinal, 1) AS smallint) AS SheetCopyOrdinal, td.Code AS TableCode,
       r.Id AS RowId, r.RowKey,
       cd.Code AS ColumnCode, cd.MonthNumber,
       CASE WHEN sp.PartState = 1 THEN pp.RegistryEntryId ELSE COALESCE(sg.RegistryEntryId, bs.BaseId) END AS PermitId,
       -- F13 p220 j5: the permit NUMBER as people know it (the entry's display, as the app names permits), not the
       -- registry code E000…; PermitId keeps the entry id.
       COALESCE(NULLIF(JSON_VALUE(CASE WHEN ISJSON(pe.DisplayL10n) = 1 THEN pe.DisplayL10n END, N'$.en'), N''), pe.Code) AS PermitCode,
       CAST(CASE WHEN rp.ColumnDefId IS NOT NULL THEN N'row' ELSE N'header' END AS nvarchar(6)) AS PermitSource,
       CAST(CASE WHEN sp.PartState = 1 THEN 1 ELSE 0 END AS bit) AS IsPart,
       pp.PartNo, pp.DayFrom, pp.DayTo,
       CASE WHEN sp.PartState = 1 THEN pp.ValueNumeric ELSE cv.ValueNumeric END AS ValueNumeric,
       cv.IsCalculated,
       CAST(COALESCE(a.Status, 0) AS tinyint) AS Status,
       CAST(0 AS bit) AS IsArchived,
       rwd.LabelL10n AS RowNameL10n,
       (SELECT rup.RowKey FROM cfg.RowDef AS rup WHERE rup.Id = rwd.ParentRowDefId) AS RowParentKey,
       CASE WHEN rwd.MonthNumber IS NOT NULL OR rwd.ParentRowDefId IS NULL OR rwd.IsDeleted = 1 THEN rwd.MonthNumber
            ELSE (SELECT rmo.MonthNumber FROM rpt.fn_MonthUnder(rwd.ParentRowDefId) AS rmo) END AS RowMonth,
       CAST(CASE WHEN tot.RowDefId IS NOT NULL THEN N'Total'
                 ELSE CASE rwd.RowKind WHEN 0 THEN N'Group' WHEN 1 THEN N'Item' WHEN 2 THEN N'Balance' WHEN 3 THEN N'Note' WHEN 4 THEN N'Header' END END AS nvarchar(10)) AS RowKind,
       pe.Code AS PermitEntryCode,
       COALESCE((SELECT pno.PermitNumber FROM rpt.fn_PermitNumber(pe.Id) AS pno), pe.Code) AS PermitNumber,
       cd.DataType, COALESCE(own.Names, sd.NameL10n) AS SheetNameL10n,
       CASE WHEN cd.IsMonthColumn = 1 THEN cd.MonthNumber END AS ColumnMonth,
       ck.Kind AS ColumnKind,
       CASE sp.PartState WHEN 1 THEN N'Valid' WHEN 2 THEN N'OutOfDate' ELSE N'None' END AS PartState
FROM doc.CellValue          AS cv
JOIN doc.TableRow           AS r  ON r.PeriodKey = cv.PeriodKey AND r.Id = cv.TableRowId AND r.IsDeleted = 0
JOIN doc.TableInstance      AS ti ON ti.PeriodKey = r.PeriodKey AND ti.Id = r.TableInstanceId
JOIN doc.Document           AS d  ON d.Id = ti.DocumentId
JOIN doc.Project            AS p  ON p.Id = d.ProjectId
LEFT JOIN rpt.fn_ArchivedMonths() AS am ON am.ProjectId = d.ProjectId AND am.PeriodKey = ti.PeriodKey
JOIN cfg.ColumnDef          AS cd ON cd.Id = cv.ColumnDefId AND cd.DataType IN (1, 2, 6)
JOIN cfg.TableDef           AS td ON td.Id = ti.TableDefId
JOIN cfg.SheetDef           AS sd ON sd.Id = td.SheetDefId
JOIN cfg.TemplateVersion    AS tv ON tv.Id = sd.TemplateVersionId
LEFT JOIN wf.ApprovalState  AS a  ON a.DocumentId = d.Id AND a.SheetDefId = sd.Id AND a.PeriodKey = cv.PeriodKey
                                 AND (a.SheetCopyId = ti.SheetCopyId OR (a.SheetCopyId IS NULL AND ti.SheetCopyId IS NULL))
LEFT JOIN doc.DocumentSheet AS dsh ON dsh.Id = ti.SheetCopyId
-- F05: a year layout keeps a table without months in its columns once, in the first month. A number of a row with a month belongs to the permits of that
-- month (YearNumbers in C#): there it is divided, and the last day of that month says whose it is. A month the project does not have counts as none.
OUTER APPLY (SELECT ofr.PeriodKey
               FROM cfg.RowDef AS mr
              CROSS APPLY (SELECT CASE WHEN mr.MonthNumber IS NOT NULL OR mr.ParentRowDefId IS NULL THEN mr.MonthNumber
                                       ELSE (SELECT rmo.MonthNumber FROM rpt.fn_MonthUnder(mr.ParentRowDefId) AS rmo) END AS MonthNumber) AS mu
               JOIN doc.Period AS ofr ON ofr.ProjectId = d.ProjectId AND ofr.PeriodKey = cv.PeriodKey / 100 * 100 + mu.MonthNumber
              WHERE tv.Layout = 1 AND td.LayoutKind = 3 AND p.PeriodKind = 0 AND ti.SheetCopyId IS NULL AND cd.MonthNumber IS NULL
                AND mr.TableDefId = td.Id AND mr.RowKey = r.RowKey AND mr.IsDeleted = 0) AS rom
LEFT JOIN doc.Period        AS per ON per.ProjectId = d.ProjectId AND per.PeriodKey = ISNULL(rom.PeriodKey, cv.PeriodKey)
-- Одиниця поділу комірки. ✎ C-10 (рішення PO 11.11): місячна колонка — свій місяць (як було); колонка без місяця — сам
-- період комірки цілими місяцями (квартал/рік; у місячному проєкті — той самий місяць), ключ частин — PeriodKey комірки.
-- NULL — одиниці немає (номер місяця поза 1..12 і період невідомий): лише кінець періоду, без поділу.
CROSS APPLY (SELECT CASE WHEN cd.MonthNumber IS NOT NULL
                         THEN CASE WHEN cd.MonthNumber BETWEEN 1 AND 12 THEN DATEFROMPARTS(cv.PeriodKey / 100, cd.MonthNumber, 1) END
                         WHEN per.PeriodStart IS NOT NULL
                         THEN DATEFROMPARTS(YEAR(per.PeriodStart), MONTH(per.PeriodStart), 1)
                         WHEN cv.PeriodKey % 100 BETWEEN 1 AND 12
                         THEN DATEFROMPARTS(cv.PeriodKey / 100, cv.PeriodKey % 100, 1) END AS MonthStart) AS mo
CROSS APPLY (SELECT CASE WHEN cd.MonthNumber IS NOT NULL THEN EOMONTH(mo.MonthStart)
                         ELSE COALESCE(per.PeriodEnd, EOMONTH(mo.MonthStart)) END AS AsOf,
                    CASE WHEN cd.MonthNumber IS NOT NULL OR per.PeriodEnd IS NULL THEN EOMONTH(mo.MonthStart)
                         ELSE EOMONTH(per.PeriodEnd) END AS UnitEnd,
                    CASE WHEN cd.MonthNumber IS NOT NULL THEN YEAR(mo.MonthStart) * 100 + MONTH(mo.MonthStart)
                         ELSE ISNULL(rom.PeriodKey, cv.PeriodKey) END AS MonthKey) AS dt
-- Under which table and column the permit changes of the row lie (F222: a move of the template takes them along for all months).
LEFT JOIN doc.ProjectTemplate AS pt ON pt.ProjectId = p.Id AND pt.TemplateId = d.TemplateId
OUTER APPLY rpt.fn_TableNow(COALESCE(pt.CurrentTemplateVersionId, p.TemplateVersionId), tv.Id, td.Id, sd.Code, td.Code) AS nt
-- Колонка дозволу рядка: та, що має історію для цього рядка, інакше перша за порядком.
OUTER APPLY (SELECT TOP (1) pc.Id AS ColumnDefId, nc.Id AS NowColumnId, nc.TableDefId AS NowTableId, pc.IsMonthColumn, pc.MonthNumber
               FROM cfg.ColumnDef AS pc
              CROSS APPLY rpt.fn_PermitColumnNow(p.Id, td.Id, nt.TableDefId, pc.Id, pc.Code) AS nc
              WHERE pc.TableDefId = td.Id AND pc.IsDeleted = 0 AND pc.DataType = 5
                AND (pc.LookupRegistryDefId IN (SELECT t.HeaderRegistryDefId FROM cfg.PermitTypeDef AS t WHERE t.Status = 1)
                     OR pc.LookupRegistryDefId IN (SELECT g.RegistryDefId FROM cfg.PermitGroup AS g))
              ORDER BY CASE WHEN EXISTS (SELECT 1 FROM doc.PermitSegment AS s WITH (FORCESEEK)
                                          WHERE s.DocumentId = d.Id AND s.TableDefId = nc.TableDefId AND s.ColumnDefId = nc.Id AND s.RowKey = r.RowKey
                                            AND EXISTS (SELECT s.SheetCopyId INTERSECT SELECT ti.SheetCopyId))
                            THEN 0 ELSE 1 END, pc.Ordinal, pc.Id) AS rp
-- Поле дозволу шапки — лише для таблиць БЕЗ колонки дозволу рядка: з історією, інакше перше за порядком.
OUTER APPLY (SELECT TOP (1) hf.Id AS HeaderFieldDefId, hv.ValueRegistryEntryId
               FROM doc.DocumentHeaderValue AS hv
               JOIN cfg.HeaderFieldDef AS hf ON hf.Id = hv.HeaderFieldDefId AND hf.IsDeleted = 0
              WHERE rp.ColumnDefId IS NULL AND hv.DocumentId = d.Id AND hv.IsEmpty = 0 AND hv.ValueRegistryEntryId IS NOT NULL
                AND (hf.LookupRegistryDefId IN (SELECT t.HeaderRegistryDefId FROM cfg.PermitTypeDef AS t WHERE t.Status = 1)
                     OR hf.LookupRegistryDefId IN (SELECT g.RegistryDefId FROM cfg.PermitGroup AS g))
              ORDER BY CASE WHEN EXISTS (SELECT 1 FROM doc.PermitSegment AS s WITH (FORCESEEK)
                                          WHERE s.DocumentId = d.Id AND s.HeaderFieldDefId = hf.Id) THEN 0 ELSE 1 END,
                       hf.Ordinal, hf.Id) AS hp
-- F229: the month whose permit counts. In a year layout the permit column belongs to one month (rpt.fn_OtherMonthOwns, asked for the whole year: the
-- first month it gives), and a permit left in another month is on no page. NULL: each month has a permit of its own.
OUTER APPLY (SELECT MIN(own.PeriodKey) AS MonthKey
               FROM rpt.fn_OtherMonthOwns(td.LayoutKind, p.PeriodKind, ti.SheetCopyId, p.Id, cv.PeriodKey / 100 * 100 + 99, rp.IsMonthColumn, rp.MonthNumber) AS own
              WHERE tv.Layout = 1 AND rp.ColumnDefId IS NOT NULL) AS om
-- Базовий дозвіл: комірка дозволу того самого рядка, інакше рядка з тим самим RowKey в іншому екземплярі року (Q-17).
-- The cell of the row itself is asked first, by its key; the year is searched only when the row has none: an instance, its row, the cell of the row,
-- in that order (TOP (1) keeps it). As one join the server chose the order over the whole view and could go through the rows of all documents a cell.
-- The row is asked by its key by name, and the changes of the permit with FORCESEEK: with old statistics the server read the whole month or table a cell.
OUTER APPLY (SELECT TOP (1) oc.ValueRegistryEntryId
               FROM doc.CellValue AS oc
              WHERE oc.PeriodKey = r.PeriodKey AND oc.TableRowId = r.Id AND oc.ColumnDefId = rp.ColumnDefId
                AND oc.IsEmpty = 0 AND oc.ValueRegistryEntryId IS NOT NULL AND ISNULL(om.MonthKey, oc.PeriodKey) = oc.PeriodKey) AS bo
CROSS APPLY (SELECT CASE WHEN rp.ColumnDefId IS NULL THEN hp.ValueRegistryEntryId
                         WHEN bo.ValueRegistryEntryId IS NOT NULL THEN bo.ValueRegistryEntryId ELSE (
             SELECT TOP (1) b.ValueRegistryEntryId
               FROM doc.TableInstance AS bi
              CROSS APPLY (SELECT TOP (1) yc.ValueRegistryEntryId
                             FROM doc.TableRow AS yr WITH (FORCESEEK (UQ_TableRow_Key (PeriodKey, TableInstanceId, RowKey)))
                            CROSS APPLY (SELECT TOP (1) kc.ValueRegistryEntryId
                                           FROM doc.CellValue AS kc
                                          WHERE kc.PeriodKey = yr.PeriodKey AND kc.TableRowId = yr.Id AND kc.ColumnDefId = rp.ColumnDefId
                                            AND kc.IsEmpty = 0 AND kc.ValueRegistryEntryId IS NOT NULL) AS yc
                            WHERE yr.PeriodKey = bi.PeriodKey AND yr.TableInstanceId = bi.Id AND yr.RowKey = r.RowKey AND yr.IsDeleted = 0) AS b
              WHERE bi.DocumentId = d.Id AND bi.TableDefId = td.Id
                AND bi.PeriodKey BETWEEN ISNULL(om.MonthKey, (cv.PeriodKey / 100) * 100) AND ISNULL(om.MonthKey, (cv.PeriodKey / 100) * 100 + 99)
                AND (bi.SheetCopyId = ti.SheetCopyId OR (bi.SheetCopyId IS NULL AND ti.SheetCopyId IS NULL))
              ORDER BY bi.PeriodKey DESC) END AS BaseId) AS bs
-- Дозвіл, чинний в останній день місяця/періоду (найпізніша зміна історії з ValidFrom <= AsOf).
-- F221: the changes of a row and those of the header are looked for apart, each by its key: with an OR all changes of all documents were read for a cell.
CROSS APPLY (SELECT CASE WHEN rp.ColumnDefId IS NOT NULL
             THEN (SELECT TOP (1) s.RegistryEntryId FROM doc.PermitSegment AS s WITH (FORCESEEK)
                    WHERE s.DocumentId = d.Id AND s.TableDefId = rp.NowTableId AND s.ColumnDefId = rp.NowColumnId AND s.RowKey = r.RowKey
                      AND s.ValidFrom <= dt.AsOf AND EXISTS (SELECT s.SheetCopyId INTERSECT SELECT ti.SheetCopyId)
                    ORDER BY s.ValidFrom DESC)
             ELSE (SELECT TOP (1) s.RegistryEntryId FROM doc.PermitSegment AS s WITH (FORCESEEK)
                    WHERE s.DocumentId = d.Id AND s.HeaderFieldDefId = hp.HeaderFieldDefId AND s.ValidFrom <= dt.AsOf
                    ORDER BY s.ValidFrom DESC) END AS RegistryEntryId) AS sg
-- Поділ: дозволів у місяці = 1 + змін історії з датою всередині місяця (зміна з 1-го місяць не ділить); комірку поділено,
-- коли кожна з цих частин має значення (як `PermitHistoryReader.IsSplit`).
-- F200: the parts of a calculated number divide it only while they give it exactly (`PermitHistoryReader.IsDivided`); else they are out of date and
-- the number goes whole to the permit of the last day. PartState: 1 - divided, 2 - out of date, 0 - neither. One reading of the parts, as before.
OUTER APPLY (SELECT CASE WHEN mo.MonthStart IS NOT NULL AND x.Spans >= 2
                         THEN (SELECT CASE WHEN COUNT(q.ValueNumeric) = x.Spans AND (cv.IsCalculated = 0 AND cd.DataType <> 6 OR SUM(q.ValueNumeric) = cv.ValueNumeric) THEN 1
                                           WHEN COUNT(q.ValueNumeric) > 0 AND (cv.IsCalculated = 1 OR cd.DataType = 6) THEN 2 ELSE 0 END
                                 FROM doc.CellPermitPart AS q
                                WHERE q.PeriodKey = dt.MonthKey AND q.DocumentId = d.Id AND q.TableDefId = td.Id
                                  AND (q.SheetCopyId = ti.SheetCopyId OR (q.SheetCopyId IS NULL AND ti.SheetCopyId IS NULL))
                                  AND q.RowKey = r.RowKey AND q.ColumnDefId = cv.ColumnDefId AND q.PartNo <= x.Spans)
                         ELSE 0 END AS PartState, x.Spans
               FROM (SELECT 1 + CASE WHEN rp.ColumnDefId IS NOT NULL
                            THEN (SELECT COUNT(*) FROM doc.PermitSegment AS s WITH (FORCESEEK)
                                   WHERE s.DocumentId = d.Id AND s.TableDefId = rp.NowTableId AND s.ColumnDefId = rp.NowColumnId AND s.RowKey = r.RowKey
                                     AND s.ValidFrom > mo.MonthStart AND s.ValidFrom <= dt.UnitEnd AND EXISTS (SELECT s.SheetCopyId INTERSECT SELECT ti.SheetCopyId))
                            ELSE (SELECT COUNT(*) FROM doc.PermitSegment AS s WITH (FORCESEEK)
                                   WHERE s.DocumentId = d.Id AND s.HeaderFieldDefId = hp.HeaderFieldDefId
                                     AND s.ValidFrom > mo.MonthStart AND s.ValidFrom <= dt.UnitEnd) END AS Spans) AS x) AS sp
-- Частини поділеної комірки (для неподіленої — один порожній рядок OUTER APPLY: комірка цілою).
OUTER APPLY (SELECT q.PartNo, q.RegistryEntryId, q.DayFrom, q.DayTo, q.ValueNumeric
               FROM doc.CellPermitPart AS q
              WHERE sp.PartState = 1 AND q.PeriodKey = dt.MonthKey AND q.DocumentId = d.Id AND q.TableDefId = td.Id
                AND (q.SheetCopyId = ti.SheetCopyId OR (q.SheetCopyId IS NULL AND ti.SheetCopyId IS NULL))
                AND q.RowKey = r.RowKey AND q.ColumnDefId = cv.ColumnDefId AND q.PartNo <= sp.Spans) AS pp
LEFT JOIN dic.RegistryEntry AS pe ON pe.Id = CASE WHEN sp.PartState = 1 THEN pp.RegistryEntryId ELSE COALESCE(sg.RegistryEntryId, bs.BaseId) END
LEFT JOIN cfg.RowDef          AS rwd ON rwd.TableDefId = ti.TableDefId AND rwd.RowKey = r.RowKey
LEFT JOIN rpt.fn_TotalRows() AS tot ON tot.RowDefId = rwd.Id
LEFT JOIN rpt.ColumnKind AS ck ON ck.ColumnDefId = cd.Id
LEFT JOIN rpt.fn_OwnSheetNames() AS own ON own.DocumentId = d.Id AND own.SheetDefId = sd.Id
WHERE NOT (tv.Layout = 1 AND CASE WHEN cd.IsMonthColumn = 1 THEN ISNULL(cd.MonthNumber, cv.PeriodKey % 100) ELSE 1 END <> cv.PeriodKey % 100
  AND EXISTS (SELECT 1 FROM rpt.fn_OtherMonthOwns(td.LayoutKind, p.PeriodKind, ti.SheetCopyId, p.Id, cv.PeriodKey, cd.IsMonthColumn, cd.MonthNumber) AS own))
  AND cv.IsEmpty = 0 AND cv.ValueNumeric IS NOT NULL
  AND (rp.ColumnDefId IS NOT NULL OR hp.HeaderFieldDefId IS NOT NULL)
  AND NOT (ISNULL(a.ApprovedRowMark, 9223372036854775807) < r.Id AND EXISTS (SELECT 1 FROM rpt.fn_LateRow(0, r.Id, a.ApprovedRowMark, tv.Layout, tv.WorkflowMode, ti.SheetCopyId, p.Id, cv.PeriodKey, ti.Id) AS late))
  AND NOT EXISTS (SELECT 1 FROM rpt.fn_LateColumns() AS lc WHERE lc.ApprovalStateId = a.Id AND lc.ColumnDefId = cv.ColumnDefId)
  AND ISNULL(am.PeriodKey, 0) <> ti.PeriodKey
UNION ALL
SELECT p.Id AS ProjectId, p.Code AS ProjectCode,
       d.Id AS DocumentId, d.BusinessKey AS DocumentKey,
       cv.PeriodKey,
       sd.Code AS SheetCode, CAST(COALESCE(dsh.CopyOrdinal, 1) AS smallint) AS SheetCopyOrdinal, td.Code AS TableCode,
       r.Id AS RowId, r.RowKey,
       cd.Code AS ColumnCode, cd.MonthNumber,
       CASE WHEN sp.PartState = 1 THEN pp.RegistryEntryId ELSE COALESCE(sg.RegistryEntryId, bs.BaseId) END AS PermitId,
       -- F13 p220 j5: the permit NUMBER as people know it (the entry's display, as the app names permits), not the
       -- registry code E000…; PermitId keeps the entry id.
       COALESCE(NULLIF(JSON_VALUE(CASE WHEN ISJSON(pe.DisplayL10n) = 1 THEN pe.DisplayL10n END, N'$.en'), N''), pe.Code) AS PermitCode,
       CAST(CASE WHEN rp.ColumnDefId IS NOT NULL THEN N'row' ELSE N'header' END AS nvarchar(6)) AS PermitSource,
       CAST(CASE WHEN sp.PartState = 1 THEN 1 ELSE 0 END AS bit) AS IsPart,
       pp.PartNo, pp.DayFrom, pp.DayTo,
       CASE WHEN sp.PartState = 1 THEN pp.ValueNumeric ELSE cv.ValueNumeric END AS ValueNumeric,
       cv.IsCalculated,
       CAST(COALESCE(a.Status, 0) AS tinyint) AS Status,
       CAST(1 AS bit) AS IsArchived,
       rwd.LabelL10n AS RowNameL10n,
       (SELECT rup.RowKey FROM cfg.RowDef AS rup WHERE rup.Id = rwd.ParentRowDefId) AS RowParentKey,
       CASE WHEN rwd.MonthNumber IS NOT NULL OR rwd.ParentRowDefId IS NULL OR rwd.IsDeleted = 1 THEN rwd.MonthNumber
            ELSE (SELECT rmo.MonthNumber FROM rpt.fn_MonthUnder(rwd.ParentRowDefId) AS rmo) END AS RowMonth,
       CAST(CASE WHEN tot.RowDefId IS NOT NULL THEN N'Total'
                 ELSE CASE rwd.RowKind WHEN 0 THEN N'Group' WHEN 1 THEN N'Item' WHEN 2 THEN N'Balance' WHEN 3 THEN N'Note' WHEN 4 THEN N'Header' END END AS nvarchar(10)) AS RowKind,
       pe.Code AS PermitEntryCode,
       COALESCE((SELECT pno.PermitNumber FROM rpt.fn_PermitNumber(pe.Id) AS pno), pe.Code) AS PermitNumber,
       cd.DataType, COALESCE(own.Names, sd.NameL10n) AS SheetNameL10n,
       CASE WHEN cd.IsMonthColumn = 1 THEN cd.MonthNumber END AS ColumnMonth,
       ck.Kind AS ColumnKind,
       CASE sp.PartState WHEN 1 THEN N'Valid' WHEN 2 THEN N'OutOfDate' ELSE N'None' END AS PartState
FROM arc.CellValue          AS cv
JOIN arc.TableRow           AS r  ON r.PeriodKey = cv.PeriodKey AND r.Id = cv.TableRowId AND r.IsDeleted = 0
-- The month as a range, the same rows. The archive has no unique key of month and Id: with "=" the server took the month off its estimate once more at this
-- join, expected one row of the archive, and so gave a permit to every row of the month before it looked which documents a list asks for.
JOIN arc.TableInstance      AS ti ON ti.PeriodKey BETWEEN r.PeriodKey AND r.PeriodKey AND ti.Id = r.TableInstanceId
JOIN doc.Document           AS d  ON d.Id = ti.DocumentId
JOIN doc.Project            AS p  ON p.Id = d.ProjectId
LEFT JOIN rpt.fn_ArchivedMonths() AS am ON am.ProjectId = d.ProjectId AND am.PeriodKey = ti.PeriodKey
JOIN cfg.ColumnDef          AS cd ON cd.Id = cv.ColumnDefId AND cd.DataType IN (1, 2, 6)
JOIN cfg.TableDef           AS td ON td.Id = ti.TableDefId
JOIN cfg.SheetDef           AS sd ON sd.Id = td.SheetDefId
JOIN cfg.TemplateVersion    AS tv ON tv.Id = sd.TemplateVersionId
LEFT JOIN wf.ApprovalState  AS a  ON a.DocumentId = d.Id AND a.SheetDefId = sd.Id AND a.PeriodKey = cv.PeriodKey
                                 AND (a.SheetCopyId = ti.SheetCopyId OR (a.SheetCopyId IS NULL AND ti.SheetCopyId IS NULL))
LEFT JOIN doc.DocumentSheet AS dsh ON dsh.Id = ti.SheetCopyId
-- F05: a year layout keeps a table without months in its columns once, in the first month. A number of a row with a month belongs to the permits of that
-- month (YearNumbers in C#): there it is divided, and the last day of that month says whose it is. A month the project does not have counts as none.
OUTER APPLY (SELECT ofr.PeriodKey
               FROM cfg.RowDef AS mr
              CROSS APPLY (SELECT CASE WHEN mr.MonthNumber IS NOT NULL OR mr.ParentRowDefId IS NULL THEN mr.MonthNumber
                                       ELSE (SELECT rmo.MonthNumber FROM rpt.fn_MonthUnder(mr.ParentRowDefId) AS rmo) END AS MonthNumber) AS mu
               JOIN doc.Period AS ofr ON ofr.ProjectId = d.ProjectId AND ofr.PeriodKey = cv.PeriodKey / 100 * 100 + mu.MonthNumber
              WHERE tv.Layout = 1 AND td.LayoutKind = 3 AND p.PeriodKind = 0 AND ti.SheetCopyId IS NULL AND cd.MonthNumber IS NULL
                AND mr.TableDefId = td.Id AND mr.RowKey = r.RowKey AND mr.IsDeleted = 0) AS rom
LEFT JOIN doc.Period        AS per ON per.ProjectId = d.ProjectId AND per.PeriodKey = ISNULL(rom.PeriodKey, cv.PeriodKey)
-- Одиниця поділу комірки. ✎ C-10 (рішення PO 11.11): місячна колонка — свій місяць (як було); колонка без місяця — сам
-- період комірки цілими місяцями (квартал/рік; у місячному проєкті — той самий місяць), ключ частин — PeriodKey комірки.
-- NULL — одиниці немає (номер місяця поза 1..12 і період невідомий): лише кінець періоду, без поділу.
CROSS APPLY (SELECT CASE WHEN cd.MonthNumber IS NOT NULL
                         THEN CASE WHEN cd.MonthNumber BETWEEN 1 AND 12 THEN DATEFROMPARTS(cv.PeriodKey / 100, cd.MonthNumber, 1) END
                         WHEN per.PeriodStart IS NOT NULL
                         THEN DATEFROMPARTS(YEAR(per.PeriodStart), MONTH(per.PeriodStart), 1)
                         WHEN cv.PeriodKey % 100 BETWEEN 1 AND 12
                         THEN DATEFROMPARTS(cv.PeriodKey / 100, cv.PeriodKey % 100, 1) END AS MonthStart) AS mo
CROSS APPLY (SELECT CASE WHEN cd.MonthNumber IS NOT NULL THEN EOMONTH(mo.MonthStart)
                         ELSE COALESCE(per.PeriodEnd, EOMONTH(mo.MonthStart)) END AS AsOf,
                    CASE WHEN cd.MonthNumber IS NOT NULL OR per.PeriodEnd IS NULL THEN EOMONTH(mo.MonthStart)
                         ELSE EOMONTH(per.PeriodEnd) END AS UnitEnd,
                    CASE WHEN cd.MonthNumber IS NOT NULL THEN YEAR(mo.MonthStart) * 100 + MONTH(mo.MonthStart)
                         ELSE ISNULL(rom.PeriodKey, cv.PeriodKey) END AS MonthKey) AS dt
-- Under which table and column the permit changes of the row lie (F222: a move of the template takes them along for all months).
LEFT JOIN doc.ProjectTemplate AS pt ON pt.ProjectId = p.Id AND pt.TemplateId = d.TemplateId
OUTER APPLY rpt.fn_TableNow(COALESCE(pt.CurrentTemplateVersionId, p.TemplateVersionId), tv.Id, td.Id, sd.Code, td.Code) AS nt
-- Колонка дозволу рядка: та, що має історію для цього рядка, інакше перша за порядком.
OUTER APPLY (SELECT TOP (1) pc.Id AS ColumnDefId, nc.Id AS NowColumnId, nc.TableDefId AS NowTableId, pc.IsMonthColumn, pc.MonthNumber
               FROM cfg.ColumnDef AS pc
              CROSS APPLY rpt.fn_PermitColumnNow(p.Id, td.Id, nt.TableDefId, pc.Id, pc.Code) AS nc
              WHERE pc.TableDefId = td.Id AND pc.IsDeleted = 0 AND pc.DataType = 5
                AND (pc.LookupRegistryDefId IN (SELECT t.HeaderRegistryDefId FROM cfg.PermitTypeDef AS t WHERE t.Status = 1)
                     OR pc.LookupRegistryDefId IN (SELECT g.RegistryDefId FROM cfg.PermitGroup AS g))
              ORDER BY CASE WHEN EXISTS (SELECT 1 FROM doc.PermitSegment AS s WITH (FORCESEEK)
                                          WHERE s.DocumentId = d.Id AND s.TableDefId = nc.TableDefId AND s.ColumnDefId = nc.Id AND s.RowKey = r.RowKey
                                            AND EXISTS (SELECT s.SheetCopyId INTERSECT SELECT ti.SheetCopyId))
                            THEN 0 ELSE 1 END, pc.Ordinal, pc.Id) AS rp
-- Поле дозволу шапки — лише для таблиць БЕЗ колонки дозволу рядка: з історією, інакше перше за порядком.
OUTER APPLY (SELECT TOP (1) hf.Id AS HeaderFieldDefId, hv.ValueRegistryEntryId
               FROM doc.DocumentHeaderValue AS hv
               JOIN cfg.HeaderFieldDef AS hf ON hf.Id = hv.HeaderFieldDefId AND hf.IsDeleted = 0
              WHERE rp.ColumnDefId IS NULL AND hv.DocumentId = d.Id AND hv.IsEmpty = 0 AND hv.ValueRegistryEntryId IS NOT NULL
                AND (hf.LookupRegistryDefId IN (SELECT t.HeaderRegistryDefId FROM cfg.PermitTypeDef AS t WHERE t.Status = 1)
                     OR hf.LookupRegistryDefId IN (SELECT g.RegistryDefId FROM cfg.PermitGroup AS g))
              ORDER BY CASE WHEN EXISTS (SELECT 1 FROM doc.PermitSegment AS s WITH (FORCESEEK)
                                          WHERE s.DocumentId = d.Id AND s.HeaderFieldDefId = hf.Id) THEN 0 ELSE 1 END,
                       hf.Ordinal, hf.Id) AS hp
-- F229: the month whose permit counts. In a year layout the permit column belongs to one month (rpt.fn_OtherMonthOwns, asked for the whole year: the
-- first month it gives), and a permit left in another month is on no page. NULL: each month has a permit of its own.
OUTER APPLY (SELECT MIN(own.PeriodKey) AS MonthKey
               FROM rpt.fn_OtherMonthOwns(td.LayoutKind, p.PeriodKind, ti.SheetCopyId, p.Id, cv.PeriodKey / 100 * 100 + 99, rp.IsMonthColumn, rp.MonthNumber) AS own
              WHERE tv.Layout = 1 AND rp.ColumnDefId IS NOT NULL) AS om
-- Базовий дозвіл: комірка дозволу того самого рядка, інакше рядка з тим самим RowKey в іншому екземплярі року (Q-17).
-- The same permit in the archive, looked for by the keys of 12-archive-tables.sql: the row's own month, then the months of the year from the last one back
-- until one has a permit. A report costs what it shows, not what the archive holds. Worked out for the whole archive at once (F249), it grew with every
-- archived year, and a report of a list of documents worked it out anew for each shown row (E09). The keys are named (FORCESEEK):
-- the steps of a row are the same on every server.
OUTER APPLY (SELECT TOP (1) oc.ValueRegistryEntryId
               FROM arc.CellValue AS oc WITH (FORCESEEK (IX_arc_CellValue_Row (PeriodKey, TableRowId, ColumnDefId)))
              WHERE oc.PeriodKey = r.PeriodKey AND oc.TableRowId = r.Id AND oc.ColumnDefId = rp.ColumnDefId AND oc.IsEmpty = 0 AND oc.ValueRegistryEntryId IS NOT NULL
                AND ISNULL(om.MonthKey, r.PeriodKey) = r.PeriodKey
              ORDER BY oc.ValueRegistryEntryId DESC) AS bo
OUTER APPLY (SELECT TOP (1) b.ValueRegistryEntryId
               FROM arc.TableInstance AS bi WITH (FORCESEEK (IX_arc_TableInstance_Document (DocumentId, TableDefId)))
               JOIN arc.TableRow AS br WITH (FORCESEEK (IX_arc_TableRow_Instance (PeriodKey, TableInstanceId, RowKey)))
                 ON br.PeriodKey = bi.PeriodKey AND br.TableInstanceId = bi.Id AND br.RowKey = r.RowKey AND br.IsDeleted = 0
               JOIN arc.CellValue AS b WITH (FORCESEEK (IX_arc_CellValue_Row (PeriodKey, TableRowId, ColumnDefId)))
                 ON b.PeriodKey = br.PeriodKey AND b.TableRowId = br.Id AND b.ColumnDefId = rp.ColumnDefId AND b.IsEmpty = 0
                                      AND b.ValueRegistryEntryId IS NOT NULL
              WHERE bo.ValueRegistryEntryId IS NULL AND bi.DocumentId = d.Id AND bi.TableDefId = td.Id AND EXISTS (SELECT bi.SheetCopyId INTERSECT SELECT ti.SheetCopyId)
                AND bi.PeriodKey BETWEEN ISNULL(om.MonthKey, cv.PeriodKey / 100 * 100) AND ISNULL(om.MonthKey, cv.PeriodKey / 100 * 100 + 99)
              ORDER BY bi.PeriodKey DESC) AS byr
CROSS APPLY (SELECT CASE WHEN rp.ColumnDefId IS NULL THEN hp.ValueRegistryEntryId ELSE ISNULL(bo.ValueRegistryEntryId, byr.ValueRegistryEntryId) END AS BaseId) AS bs
-- Дозвіл, чинний в останній день місяця/періоду (найпізніша зміна історії з ValidFrom <= AsOf).
-- F221: the changes of a row and those of the header are looked for apart, each by its key: with an OR all changes of all documents were read for a cell.
CROSS APPLY (SELECT CASE WHEN rp.ColumnDefId IS NOT NULL
             THEN (SELECT TOP (1) s.RegistryEntryId FROM doc.PermitSegment AS s WITH (FORCESEEK)
                    WHERE s.DocumentId = d.Id AND s.TableDefId = rp.NowTableId AND s.ColumnDefId = rp.NowColumnId AND s.RowKey = r.RowKey
                      AND s.ValidFrom <= dt.AsOf AND EXISTS (SELECT s.SheetCopyId INTERSECT SELECT ti.SheetCopyId)
                    ORDER BY s.ValidFrom DESC)
             ELSE (SELECT TOP (1) s.RegistryEntryId FROM doc.PermitSegment AS s WITH (FORCESEEK)
                    WHERE s.DocumentId = d.Id AND s.HeaderFieldDefId = hp.HeaderFieldDefId AND s.ValidFrom <= dt.AsOf
                    ORDER BY s.ValidFrom DESC) END AS RegistryEntryId) AS sg
-- Поділ: дозволів у місяці = 1 + змін історії з датою всередині місяця (зміна з 1-го місяць не ділить); комірку поділено,
-- коли кожна з цих частин має значення (як `PermitHistoryReader.IsSplit`).
-- F200: the parts of a calculated number divide it only while they give it exactly (`PermitHistoryReader.IsDivided`); else they are out of date and
-- the number goes whole to the permit of the last day. PartState: 1 - divided, 2 - out of date, 0 - neither. One reading of the parts, as before.
OUTER APPLY (SELECT CASE WHEN mo.MonthStart IS NOT NULL AND x.Spans >= 2
                         THEN (SELECT CASE WHEN COUNT(q.ValueNumeric) = x.Spans AND (cv.IsCalculated = 0 AND cd.DataType <> 6 OR SUM(q.ValueNumeric) = cv.ValueNumeric) THEN 1
                                           WHEN COUNT(q.ValueNumeric) > 0 AND (cv.IsCalculated = 1 OR cd.DataType = 6) THEN 2 ELSE 0 END
                                 FROM rpt.fn_ArchivedParts() AS q
                                WHERE q.PeriodKey = dt.MonthKey AND q.DocumentId = d.Id AND q.TableDefId = td.Id
                                  AND (q.SheetCopyId = ti.SheetCopyId OR (q.SheetCopyId IS NULL AND ti.SheetCopyId IS NULL))
                                  AND q.RowKey = r.RowKey AND q.ColumnDefId = cv.ColumnDefId AND q.PartNo <= x.Spans)
                         ELSE 0 END AS PartState, x.Spans
               FROM (SELECT 1 + CASE WHEN rp.ColumnDefId IS NOT NULL
                            THEN (SELECT COUNT(*) FROM doc.PermitSegment AS s WITH (FORCESEEK)
                                   WHERE s.DocumentId = d.Id AND s.TableDefId = rp.NowTableId AND s.ColumnDefId = rp.NowColumnId AND s.RowKey = r.RowKey
                                     AND s.ValidFrom > mo.MonthStart AND s.ValidFrom <= dt.UnitEnd AND EXISTS (SELECT s.SheetCopyId INTERSECT SELECT ti.SheetCopyId))
                            ELSE (SELECT COUNT(*) FROM doc.PermitSegment AS s WITH (FORCESEEK)
                                   WHERE s.DocumentId = d.Id AND s.HeaderFieldDefId = hp.HeaderFieldDefId
                                     AND s.ValidFrom > mo.MonthStart AND s.ValidFrom <= dt.UnitEnd) END AS Spans) AS x) AS sp
-- Частини поділеної комірки (для неподіленої — один порожній рядок OUTER APPLY: комірка цілою).
OUTER APPLY (SELECT q.PartNo, q.RegistryEntryId, q.DayFrom, q.DayTo, q.ValueNumeric
               FROM rpt.fn_ArchivedParts() AS q
              WHERE sp.PartState = 1 AND q.PeriodKey = dt.MonthKey AND q.DocumentId = d.Id AND q.TableDefId = td.Id
                AND (q.SheetCopyId = ti.SheetCopyId OR (q.SheetCopyId IS NULL AND ti.SheetCopyId IS NULL))
                AND q.RowKey = r.RowKey AND q.ColumnDefId = cv.ColumnDefId AND q.PartNo <= sp.Spans) AS pp
LEFT JOIN dic.RegistryEntry AS pe ON pe.Id = CASE WHEN sp.PartState = 1 THEN pp.RegistryEntryId ELSE COALESCE(sg.RegistryEntryId, bs.BaseId) END
LEFT JOIN cfg.RowDef          AS rwd ON rwd.TableDefId = ti.TableDefId AND rwd.RowKey = r.RowKey
LEFT JOIN rpt.fn_TotalRows() AS tot ON tot.RowDefId = rwd.Id
LEFT JOIN rpt.ColumnKind AS ck ON ck.ColumnDefId = cd.Id
LEFT JOIN rpt.fn_OwnSheetNames() AS own ON own.DocumentId = d.Id AND own.SheetDefId = sd.Id
WHERE NOT (tv.Layout = 1 AND CASE WHEN cd.IsMonthColumn = 1 THEN ISNULL(cd.MonthNumber, cv.PeriodKey % 100) ELSE 1 END <> cv.PeriodKey % 100
  AND EXISTS (SELECT 1 FROM rpt.fn_OtherMonthOwns(td.LayoutKind, p.PeriodKind, ti.SheetCopyId, p.Id, cv.PeriodKey, cd.IsMonthColumn, cd.MonthNumber) AS own))
  AND cv.IsEmpty = 0 AND cv.ValueNumeric IS NOT NULL
  AND (rp.ColumnDefId IS NOT NULL OR hp.HeaderFieldDefId IS NOT NULL)
  AND NOT (ISNULL(a.ApprovedRowMark, 9223372036854775807) < r.Id AND EXISTS (SELECT 1 FROM rpt.fn_LateRow(1, r.Id, a.ApprovedRowMark, tv.Layout, tv.WorkflowMode, ti.SheetCopyId, p.Id, cv.PeriodKey, ti.Id) AS late))
  AND NOT EXISTS (SELECT 1 FROM rpt.fn_LateColumns() AS lc WHERE lc.ApprovalStateId = a.Id AND lc.ColumnDefId = cv.ColumnDefId)
  AND am.PeriodKey = ti.PeriodKey
UNION ALL
-- F60: as in rpt.v_DocumentCells; the permit is that of the month the value lies in.
SELECT p.Id AS ProjectId, p.Code AS ProjectCode,
       d.Id AS DocumentId, d.BusinessKey AS DocumentKey,
       mv.ShownIn,
       sd.Code AS SheetCode, CAST(COALESCE(dsh.CopyOrdinal, 1) AS smallint) AS SheetCopyOrdinal, td.Code AS TableCode,
       r.Id AS RowId, r.RowKey,
       cd.Code AS ColumnCode, cd.MonthNumber,
       CASE WHEN sp.PartState = 1 THEN pp.RegistryEntryId ELSE COALESCE(sg.RegistryEntryId, bs.BaseId) END AS PermitId,
       -- F13 p220 j5: the permit NUMBER as people know it (the entry's display, as the app names permits), not the
       -- registry code E000…; PermitId keeps the entry id.
       COALESCE(NULLIF(JSON_VALUE(CASE WHEN ISJSON(pe.DisplayL10n) = 1 THEN pe.DisplayL10n END, N'$.en'), N''), pe.Code) AS PermitCode,
       CAST(CASE WHEN rp.ColumnDefId IS NOT NULL THEN N'row' ELSE N'header' END AS nvarchar(6)) AS PermitSource,
       CAST(CASE WHEN sp.PartState = 1 THEN 1 ELSE 0 END AS bit) AS IsPart,
       pp.PartNo, pp.DayFrom, pp.DayTo,
       CASE WHEN sp.PartState = 1 THEN pp.ValueNumeric ELSE cv.ValueNumeric END AS ValueNumeric,
       cv.IsCalculated,
       CAST(COALESCE(a.Status, 0) AS tinyint) AS Status,
       CAST(0 AS bit) AS IsArchived,
       rwd.LabelL10n AS RowNameL10n,
       (SELECT rup.RowKey FROM cfg.RowDef AS rup WHERE rup.Id = rwd.ParentRowDefId) AS RowParentKey,
       CASE WHEN rwd.MonthNumber IS NOT NULL OR rwd.ParentRowDefId IS NULL OR rwd.IsDeleted = 1 THEN rwd.MonthNumber
            ELSE (SELECT rmo.MonthNumber FROM rpt.fn_MonthUnder(rwd.ParentRowDefId) AS rmo) END AS RowMonth,
       CAST(CASE WHEN tot.RowDefId IS NOT NULL THEN N'Total'
                 ELSE CASE rwd.RowKind WHEN 0 THEN N'Group' WHEN 1 THEN N'Item' WHEN 2 THEN N'Balance' WHEN 3 THEN N'Note' WHEN 4 THEN N'Header' END END AS nvarchar(10)) AS RowKind,
       pe.Code AS PermitEntryCode,
       COALESCE((SELECT pno.PermitNumber FROM rpt.fn_PermitNumber(pe.Id) AS pno), pe.Code) AS PermitNumber,
       cd.DataType, COALESCE(own.Names, sd.NameL10n) AS SheetNameL10n,
       CASE WHEN cd.IsMonthColumn = 1 THEN cd.MonthNumber END AS ColumnMonth,
       ck.Kind AS ColumnKind,
       CASE sp.PartState WHEN 1 THEN N'Valid' WHEN 2 THEN N'OutOfDate' ELSE N'None' END AS PartState
FROM rpt.fn_LateYearValues() AS mv
JOIN doc.TableInstance      AS ti ON ti.PeriodKey = mv.PeriodKey AND ti.DocumentId = mv.DocumentId AND ti.TableDefId = mv.TableDefId AND ti.SheetCopyId IS NULL
JOIN doc.TableRow           AS r  ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id AND r.IsDeleted = 0
JOIN doc.CellValue          AS cv ON cv.PeriodKey = r.PeriodKey AND cv.TableRowId = r.Id AND cv.ColumnDefId = mv.ColumnDefId
JOIN doc.Document           AS d  ON d.Id = ti.DocumentId
JOIN doc.Project            AS p  ON p.Id = mv.ProjectId
JOIN cfg.ColumnDef          AS cd ON cd.Id = cv.ColumnDefId AND cd.DataType IN (1, 2, 6)
JOIN cfg.TableDef           AS td ON td.Id = ti.TableDefId
JOIN cfg.SheetDef           AS sd ON sd.Id = td.SheetDefId
JOIN cfg.TemplateVersion    AS tv ON tv.Id = sd.TemplateVersionId
LEFT JOIN wf.ApprovalState  AS a  ON a.DocumentId = d.Id AND a.SheetDefId = sd.Id AND a.PeriodKey = mv.ShownIn
                                 AND (a.SheetCopyId = ti.SheetCopyId OR (a.SheetCopyId IS NULL AND ti.SheetCopyId IS NULL))
LEFT JOIN doc.DocumentSheet AS dsh ON dsh.Id = ti.SheetCopyId
-- F05: a year layout keeps a table without months in its columns once, in the first month. A number of a row with a month belongs to the permits of that
-- month (YearNumbers in C#): there it is divided, and the last day of that month says whose it is. A month the project does not have counts as none.
OUTER APPLY (SELECT ofr.PeriodKey
               FROM cfg.RowDef AS mr
              CROSS APPLY (SELECT CASE WHEN mr.MonthNumber IS NOT NULL OR mr.ParentRowDefId IS NULL THEN mr.MonthNumber
                                       ELSE (SELECT rmo.MonthNumber FROM rpt.fn_MonthUnder(mr.ParentRowDefId) AS rmo) END AS MonthNumber) AS mu
               JOIN doc.Period AS ofr ON ofr.ProjectId = d.ProjectId AND ofr.PeriodKey = cv.PeriodKey / 100 * 100 + mu.MonthNumber
              WHERE tv.Layout = 1 AND td.LayoutKind = 3 AND p.PeriodKind = 0 AND ti.SheetCopyId IS NULL AND cd.MonthNumber IS NULL
                AND mr.TableDefId = td.Id AND mr.RowKey = r.RowKey AND mr.IsDeleted = 0) AS rom
LEFT JOIN doc.Period        AS per ON per.ProjectId = d.ProjectId AND per.PeriodKey = ISNULL(rom.PeriodKey, cv.PeriodKey)
-- Одиниця поділу комірки. ✎ C-10 (рішення PO 11.11): місячна колонка — свій місяць (як було); колонка без місяця — сам
-- період комірки цілими місяцями (квартал/рік; у місячному проєкті — той самий місяць), ключ частин — PeriodKey комірки.
-- NULL — одиниці немає (номер місяця поза 1..12 і період невідомий): лише кінець періоду, без поділу.
CROSS APPLY (SELECT CASE WHEN cd.MonthNumber IS NOT NULL
                         THEN CASE WHEN cd.MonthNumber BETWEEN 1 AND 12 THEN DATEFROMPARTS(cv.PeriodKey / 100, cd.MonthNumber, 1) END
                         WHEN per.PeriodStart IS NOT NULL
                         THEN DATEFROMPARTS(YEAR(per.PeriodStart), MONTH(per.PeriodStart), 1)
                         WHEN cv.PeriodKey % 100 BETWEEN 1 AND 12
                         THEN DATEFROMPARTS(cv.PeriodKey / 100, cv.PeriodKey % 100, 1) END AS MonthStart) AS mo
CROSS APPLY (SELECT CASE WHEN cd.MonthNumber IS NOT NULL THEN EOMONTH(mo.MonthStart)
                         ELSE COALESCE(per.PeriodEnd, EOMONTH(mo.MonthStart)) END AS AsOf,
                    CASE WHEN cd.MonthNumber IS NOT NULL OR per.PeriodEnd IS NULL THEN EOMONTH(mo.MonthStart)
                         ELSE EOMONTH(per.PeriodEnd) END AS UnitEnd,
                    CASE WHEN cd.MonthNumber IS NOT NULL THEN YEAR(mo.MonthStart) * 100 + MONTH(mo.MonthStart)
                         ELSE ISNULL(rom.PeriodKey, cv.PeriodKey) END AS MonthKey) AS dt
-- Under which table and column the permit changes of the row lie (F222: a move of the template takes them along for all months).
LEFT JOIN doc.ProjectTemplate AS pt ON pt.ProjectId = p.Id AND pt.TemplateId = d.TemplateId
OUTER APPLY rpt.fn_TableNow(COALESCE(pt.CurrentTemplateVersionId, p.TemplateVersionId), tv.Id, td.Id, sd.Code, td.Code) AS nt
-- Колонка дозволу рядка: та, що має історію для цього рядка, інакше перша за порядком.
OUTER APPLY (SELECT TOP (1) pc.Id AS ColumnDefId, nc.Id AS NowColumnId, nc.TableDefId AS NowTableId, pc.IsMonthColumn, pc.MonthNumber
               FROM cfg.ColumnDef AS pc
              CROSS APPLY rpt.fn_PermitColumnNow(p.Id, td.Id, nt.TableDefId, pc.Id, pc.Code) AS nc
              WHERE pc.TableDefId = td.Id AND pc.IsDeleted = 0 AND pc.DataType = 5
                AND (pc.LookupRegistryDefId IN (SELECT t.HeaderRegistryDefId FROM cfg.PermitTypeDef AS t WHERE t.Status = 1)
                     OR pc.LookupRegistryDefId IN (SELECT g.RegistryDefId FROM cfg.PermitGroup AS g))
              ORDER BY CASE WHEN EXISTS (SELECT 1 FROM doc.PermitSegment AS s WITH (FORCESEEK)
                                          WHERE s.DocumentId = d.Id AND s.TableDefId = nc.TableDefId AND s.ColumnDefId = nc.Id AND s.RowKey = r.RowKey
                                            AND EXISTS (SELECT s.SheetCopyId INTERSECT SELECT ti.SheetCopyId))
                            THEN 0 ELSE 1 END, pc.Ordinal, pc.Id) AS rp
-- Поле дозволу шапки — лише для таблиць БЕЗ колонки дозволу рядка: з історією, інакше перше за порядком.
OUTER APPLY (SELECT TOP (1) hf.Id AS HeaderFieldDefId, hv.ValueRegistryEntryId
               FROM doc.DocumentHeaderValue AS hv
               JOIN cfg.HeaderFieldDef AS hf ON hf.Id = hv.HeaderFieldDefId AND hf.IsDeleted = 0
              WHERE rp.ColumnDefId IS NULL AND hv.DocumentId = d.Id AND hv.IsEmpty = 0 AND hv.ValueRegistryEntryId IS NOT NULL
                AND (hf.LookupRegistryDefId IN (SELECT t.HeaderRegistryDefId FROM cfg.PermitTypeDef AS t WHERE t.Status = 1)
                     OR hf.LookupRegistryDefId IN (SELECT g.RegistryDefId FROM cfg.PermitGroup AS g))
              ORDER BY CASE WHEN EXISTS (SELECT 1 FROM doc.PermitSegment AS s WITH (FORCESEEK)
                                          WHERE s.DocumentId = d.Id AND s.HeaderFieldDefId = hf.Id) THEN 0 ELSE 1 END,
                       hf.Ordinal, hf.Id) AS hp
-- F229: the month whose permit counts. In a year layout the permit column belongs to one month (rpt.fn_OtherMonthOwns, asked for the whole year: the
-- first month it gives), and a permit left in another month is on no page. NULL: each month has a permit of its own.
OUTER APPLY (SELECT MIN(own.PeriodKey) AS MonthKey
               FROM rpt.fn_OtherMonthOwns(td.LayoutKind, p.PeriodKind, ti.SheetCopyId, p.Id, cv.PeriodKey / 100 * 100 + 99, rp.IsMonthColumn, rp.MonthNumber) AS own
              WHERE tv.Layout = 1 AND rp.ColumnDefId IS NOT NULL) AS om
-- Базовий дозвіл: комірка дозволу того самого рядка, інакше рядка з тим самим RowKey в іншому екземплярі року (Q-17).
-- The cell of the row itself is asked first, by its key; the year is searched only when the row has none: an instance, its row, the cell of the row,
-- in that order (TOP (1) keeps it). As one join the server chose the order over the whole view and could go through the rows of all documents a cell.
-- The row is asked by its key by name, and the changes of the permit with FORCESEEK: with old statistics the server read the whole month or table a cell.
OUTER APPLY (SELECT TOP (1) oc.ValueRegistryEntryId
               FROM doc.CellValue AS oc
              WHERE oc.PeriodKey = r.PeriodKey AND oc.TableRowId = r.Id AND oc.ColumnDefId = rp.ColumnDefId
                AND oc.IsEmpty = 0 AND oc.ValueRegistryEntryId IS NOT NULL AND ISNULL(om.MonthKey, oc.PeriodKey) = oc.PeriodKey) AS bo
CROSS APPLY (SELECT CASE WHEN rp.ColumnDefId IS NULL THEN hp.ValueRegistryEntryId
                         WHEN bo.ValueRegistryEntryId IS NOT NULL THEN bo.ValueRegistryEntryId ELSE (
             SELECT TOP (1) b.ValueRegistryEntryId
               FROM doc.TableInstance AS bi
              CROSS APPLY (SELECT TOP (1) yc.ValueRegistryEntryId
                             FROM doc.TableRow AS yr WITH (FORCESEEK (UQ_TableRow_Key (PeriodKey, TableInstanceId, RowKey)))
                            CROSS APPLY (SELECT TOP (1) kc.ValueRegistryEntryId
                                           FROM doc.CellValue AS kc
                                          WHERE kc.PeriodKey = yr.PeriodKey AND kc.TableRowId = yr.Id AND kc.ColumnDefId = rp.ColumnDefId
                                            AND kc.IsEmpty = 0 AND kc.ValueRegistryEntryId IS NOT NULL) AS yc
                            WHERE yr.PeriodKey = bi.PeriodKey AND yr.TableInstanceId = bi.Id AND yr.RowKey = r.RowKey AND yr.IsDeleted = 0) AS b
              WHERE bi.DocumentId = d.Id AND bi.TableDefId = td.Id
                AND bi.PeriodKey BETWEEN ISNULL(om.MonthKey, (cv.PeriodKey / 100) * 100) AND ISNULL(om.MonthKey, (cv.PeriodKey / 100) * 100 + 99)
                AND (bi.SheetCopyId = ti.SheetCopyId OR (bi.SheetCopyId IS NULL AND ti.SheetCopyId IS NULL))
              ORDER BY bi.PeriodKey DESC) END AS BaseId) AS bs
-- Дозвіл, чинний в останній день місяця/періоду (найпізніша зміна історії з ValidFrom <= AsOf).
-- F221: the changes of a row and those of the header are looked for apart, each by its key: with an OR all changes of all documents were read for a cell.
CROSS APPLY (SELECT CASE WHEN rp.ColumnDefId IS NOT NULL
             THEN (SELECT TOP (1) s.RegistryEntryId FROM doc.PermitSegment AS s WITH (FORCESEEK)
                    WHERE s.DocumentId = d.Id AND s.TableDefId = rp.NowTableId AND s.ColumnDefId = rp.NowColumnId AND s.RowKey = r.RowKey
                      AND s.ValidFrom <= dt.AsOf AND EXISTS (SELECT s.SheetCopyId INTERSECT SELECT ti.SheetCopyId)
                    ORDER BY s.ValidFrom DESC)
             ELSE (SELECT TOP (1) s.RegistryEntryId FROM doc.PermitSegment AS s WITH (FORCESEEK)
                    WHERE s.DocumentId = d.Id AND s.HeaderFieldDefId = hp.HeaderFieldDefId AND s.ValidFrom <= dt.AsOf
                    ORDER BY s.ValidFrom DESC) END AS RegistryEntryId) AS sg
-- Поділ: дозволів у місяці = 1 + змін історії з датою всередині місяця (зміна з 1-го місяць не ділить); комірку поділено,
-- коли кожна з цих частин має значення (як `PermitHistoryReader.IsSplit`).
-- F200: the parts of a calculated number divide it only while they give it exactly (`PermitHistoryReader.IsDivided`); else they are out of date and
-- the number goes whole to the permit of the last day. PartState: 1 - divided, 2 - out of date, 0 - neither. One reading of the parts, as before.
OUTER APPLY (SELECT CASE WHEN mo.MonthStart IS NOT NULL AND x.Spans >= 2
                         THEN (SELECT CASE WHEN COUNT(q.ValueNumeric) = x.Spans AND (cv.IsCalculated = 0 AND cd.DataType <> 6 OR SUM(q.ValueNumeric) = cv.ValueNumeric) THEN 1
                                           WHEN COUNT(q.ValueNumeric) > 0 AND (cv.IsCalculated = 1 OR cd.DataType = 6) THEN 2 ELSE 0 END
                                 FROM doc.CellPermitPart AS q
                                WHERE q.PeriodKey = dt.MonthKey AND q.DocumentId = d.Id AND q.TableDefId = td.Id
                                  AND (q.SheetCopyId = ti.SheetCopyId OR (q.SheetCopyId IS NULL AND ti.SheetCopyId IS NULL))
                                  AND q.RowKey = r.RowKey AND q.ColumnDefId = cv.ColumnDefId AND q.PartNo <= x.Spans)
                         ELSE 0 END AS PartState, x.Spans
               FROM (SELECT 1 + CASE WHEN rp.ColumnDefId IS NOT NULL
                            THEN (SELECT COUNT(*) FROM doc.PermitSegment AS s WITH (FORCESEEK)
                                   WHERE s.DocumentId = d.Id AND s.TableDefId = rp.NowTableId AND s.ColumnDefId = rp.NowColumnId AND s.RowKey = r.RowKey
                                     AND s.ValidFrom > mo.MonthStart AND s.ValidFrom <= dt.UnitEnd AND EXISTS (SELECT s.SheetCopyId INTERSECT SELECT ti.SheetCopyId))
                            ELSE (SELECT COUNT(*) FROM doc.PermitSegment AS s WITH (FORCESEEK)
                                   WHERE s.DocumentId = d.Id AND s.HeaderFieldDefId = hp.HeaderFieldDefId
                                     AND s.ValidFrom > mo.MonthStart AND s.ValidFrom <= dt.UnitEnd) END AS Spans) AS x) AS sp
-- Частини поділеної комірки (для неподіленої — один порожній рядок OUTER APPLY: комірка цілою).
OUTER APPLY (SELECT q.PartNo, q.RegistryEntryId, q.DayFrom, q.DayTo, q.ValueNumeric
               FROM doc.CellPermitPart AS q
              WHERE sp.PartState = 1 AND q.PeriodKey = dt.MonthKey AND q.DocumentId = d.Id AND q.TableDefId = td.Id
                AND (q.SheetCopyId = ti.SheetCopyId OR (q.SheetCopyId IS NULL AND ti.SheetCopyId IS NULL))
                AND q.RowKey = r.RowKey AND q.ColumnDefId = cv.ColumnDefId AND q.PartNo <= sp.Spans) AS pp
LEFT JOIN dic.RegistryEntry AS pe ON pe.Id = CASE WHEN sp.PartState = 1 THEN pp.RegistryEntryId ELSE COALESCE(sg.RegistryEntryId, bs.BaseId) END
LEFT JOIN cfg.RowDef          AS rwd ON rwd.TableDefId = ti.TableDefId AND rwd.RowKey = r.RowKey
LEFT JOIN rpt.fn_TotalRows() AS tot ON tot.RowDefId = rwd.Id
LEFT JOIN rpt.ColumnKind AS ck ON ck.ColumnDefId = cd.Id
LEFT JOIN rpt.fn_OwnSheetNames() AS own ON own.DocumentId = d.Id AND own.SheetDefId = sd.Id
WHERE cv.IsEmpty = 0 AND cv.ValueNumeric IS NOT NULL
  AND (rp.ColumnDefId IS NOT NULL OR hp.HeaderFieldDefId IS NOT NULL)
  AND mv.IsArchived = 0
UNION ALL
-- F60: as in rpt.v_DocumentCells; the permit is that of the month the value lies in.
SELECT p.Id AS ProjectId, p.Code AS ProjectCode,
       d.Id AS DocumentId, d.BusinessKey AS DocumentKey,
       mv.ShownIn,
       sd.Code AS SheetCode, CAST(COALESCE(dsh.CopyOrdinal, 1) AS smallint) AS SheetCopyOrdinal, td.Code AS TableCode,
       r.Id AS RowId, r.RowKey,
       cd.Code AS ColumnCode, cd.MonthNumber,
       CASE WHEN sp.PartState = 1 THEN pp.RegistryEntryId ELSE COALESCE(sg.RegistryEntryId, bs.BaseId) END AS PermitId,
       -- F13 p220 j5: the permit NUMBER as people know it (the entry's display, as the app names permits), not the
       -- registry code E000…; PermitId keeps the entry id.
       COALESCE(NULLIF(JSON_VALUE(CASE WHEN ISJSON(pe.DisplayL10n) = 1 THEN pe.DisplayL10n END, N'$.en'), N''), pe.Code) AS PermitCode,
       CAST(CASE WHEN rp.ColumnDefId IS NOT NULL THEN N'row' ELSE N'header' END AS nvarchar(6)) AS PermitSource,
       CAST(CASE WHEN sp.PartState = 1 THEN 1 ELSE 0 END AS bit) AS IsPart,
       pp.PartNo, pp.DayFrom, pp.DayTo,
       CASE WHEN sp.PartState = 1 THEN pp.ValueNumeric ELSE cv.ValueNumeric END AS ValueNumeric,
       cv.IsCalculated,
       CAST(COALESCE(a.Status, 0) AS tinyint) AS Status,
       CAST(1 AS bit) AS IsArchived,
       rwd.LabelL10n AS RowNameL10n,
       (SELECT rup.RowKey FROM cfg.RowDef AS rup WHERE rup.Id = rwd.ParentRowDefId) AS RowParentKey,
       CASE WHEN rwd.MonthNumber IS NOT NULL OR rwd.ParentRowDefId IS NULL OR rwd.IsDeleted = 1 THEN rwd.MonthNumber
            ELSE (SELECT rmo.MonthNumber FROM rpt.fn_MonthUnder(rwd.ParentRowDefId) AS rmo) END AS RowMonth,
       CAST(CASE WHEN tot.RowDefId IS NOT NULL THEN N'Total'
                 ELSE CASE rwd.RowKind WHEN 0 THEN N'Group' WHEN 1 THEN N'Item' WHEN 2 THEN N'Balance' WHEN 3 THEN N'Note' WHEN 4 THEN N'Header' END END AS nvarchar(10)) AS RowKind,
       pe.Code AS PermitEntryCode,
       COALESCE((SELECT pno.PermitNumber FROM rpt.fn_PermitNumber(pe.Id) AS pno), pe.Code) AS PermitNumber,
       cd.DataType, COALESCE(own.Names, sd.NameL10n) AS SheetNameL10n,
       CASE WHEN cd.IsMonthColumn = 1 THEN cd.MonthNumber END AS ColumnMonth,
       ck.Kind AS ColumnKind,
       CASE sp.PartState WHEN 1 THEN N'Valid' WHEN 2 THEN N'OutOfDate' ELSE N'None' END AS PartState
FROM rpt.fn_LateYearValues() AS mv
JOIN arc.TableInstance      AS ti ON ti.PeriodKey = mv.PeriodKey AND ti.DocumentId = mv.DocumentId AND ti.TableDefId = mv.TableDefId AND ti.SheetCopyId IS NULL
JOIN arc.TableRow           AS r  ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id AND r.IsDeleted = 0
JOIN arc.CellValue          AS cv ON cv.PeriodKey = r.PeriodKey AND cv.TableRowId = r.Id AND cv.ColumnDefId = mv.ColumnDefId
JOIN doc.Document           AS d  ON d.Id = ti.DocumentId
JOIN doc.Project            AS p  ON p.Id = mv.ProjectId
JOIN cfg.ColumnDef          AS cd ON cd.Id = cv.ColumnDefId AND cd.DataType IN (1, 2, 6)
JOIN cfg.TableDef           AS td ON td.Id = ti.TableDefId
JOIN cfg.SheetDef           AS sd ON sd.Id = td.SheetDefId
JOIN cfg.TemplateVersion    AS tv ON tv.Id = sd.TemplateVersionId
LEFT JOIN wf.ApprovalState  AS a  ON a.DocumentId = d.Id AND a.SheetDefId = sd.Id AND a.PeriodKey = mv.ShownIn
                                 AND (a.SheetCopyId = ti.SheetCopyId OR (a.SheetCopyId IS NULL AND ti.SheetCopyId IS NULL))
LEFT JOIN doc.DocumentSheet AS dsh ON dsh.Id = ti.SheetCopyId
-- F05: a year layout keeps a table without months in its columns once, in the first month. A number of a row with a month belongs to the permits of that
-- month (YearNumbers in C#): there it is divided, and the last day of that month says whose it is. A month the project does not have counts as none.
OUTER APPLY (SELECT ofr.PeriodKey
               FROM cfg.RowDef AS mr
              CROSS APPLY (SELECT CASE WHEN mr.MonthNumber IS NOT NULL OR mr.ParentRowDefId IS NULL THEN mr.MonthNumber
                                       ELSE (SELECT rmo.MonthNumber FROM rpt.fn_MonthUnder(mr.ParentRowDefId) AS rmo) END AS MonthNumber) AS mu
               JOIN doc.Period AS ofr ON ofr.ProjectId = d.ProjectId AND ofr.PeriodKey = cv.PeriodKey / 100 * 100 + mu.MonthNumber
              WHERE tv.Layout = 1 AND td.LayoutKind = 3 AND p.PeriodKind = 0 AND ti.SheetCopyId IS NULL AND cd.MonthNumber IS NULL
                AND mr.TableDefId = td.Id AND mr.RowKey = r.RowKey AND mr.IsDeleted = 0) AS rom
LEFT JOIN doc.Period        AS per ON per.ProjectId = d.ProjectId AND per.PeriodKey = ISNULL(rom.PeriodKey, cv.PeriodKey)
-- Одиниця поділу комірки. ✎ C-10 (рішення PO 11.11): місячна колонка — свій місяць (як було); колонка без місяця — сам
-- період комірки цілими місяцями (квартал/рік; у місячному проєкті — той самий місяць), ключ частин — PeriodKey комірки.
-- NULL — одиниці немає (номер місяця поза 1..12 і період невідомий): лише кінець періоду, без поділу.
CROSS APPLY (SELECT CASE WHEN cd.MonthNumber IS NOT NULL
                         THEN CASE WHEN cd.MonthNumber BETWEEN 1 AND 12 THEN DATEFROMPARTS(cv.PeriodKey / 100, cd.MonthNumber, 1) END
                         WHEN per.PeriodStart IS NOT NULL
                         THEN DATEFROMPARTS(YEAR(per.PeriodStart), MONTH(per.PeriodStart), 1)
                         WHEN cv.PeriodKey % 100 BETWEEN 1 AND 12
                         THEN DATEFROMPARTS(cv.PeriodKey / 100, cv.PeriodKey % 100, 1) END AS MonthStart) AS mo
CROSS APPLY (SELECT CASE WHEN cd.MonthNumber IS NOT NULL THEN EOMONTH(mo.MonthStart)
                         ELSE COALESCE(per.PeriodEnd, EOMONTH(mo.MonthStart)) END AS AsOf,
                    CASE WHEN cd.MonthNumber IS NOT NULL OR per.PeriodEnd IS NULL THEN EOMONTH(mo.MonthStart)
                         ELSE EOMONTH(per.PeriodEnd) END AS UnitEnd,
                    CASE WHEN cd.MonthNumber IS NOT NULL THEN YEAR(mo.MonthStart) * 100 + MONTH(mo.MonthStart)
                         ELSE ISNULL(rom.PeriodKey, cv.PeriodKey) END AS MonthKey) AS dt
-- Under which table and column the permit changes of the row lie (F222: a move of the template takes them along for all months).
LEFT JOIN doc.ProjectTemplate AS pt ON pt.ProjectId = p.Id AND pt.TemplateId = d.TemplateId
OUTER APPLY rpt.fn_TableNow(COALESCE(pt.CurrentTemplateVersionId, p.TemplateVersionId), tv.Id, td.Id, sd.Code, td.Code) AS nt
-- Колонка дозволу рядка: та, що має історію для цього рядка, інакше перша за порядком.
OUTER APPLY (SELECT TOP (1) pc.Id AS ColumnDefId, nc.Id AS NowColumnId, nc.TableDefId AS NowTableId, pc.IsMonthColumn, pc.MonthNumber
               FROM cfg.ColumnDef AS pc
              CROSS APPLY rpt.fn_PermitColumnNow(p.Id, td.Id, nt.TableDefId, pc.Id, pc.Code) AS nc
              WHERE pc.TableDefId = td.Id AND pc.IsDeleted = 0 AND pc.DataType = 5
                AND (pc.LookupRegistryDefId IN (SELECT t.HeaderRegistryDefId FROM cfg.PermitTypeDef AS t WHERE t.Status = 1)
                     OR pc.LookupRegistryDefId IN (SELECT g.RegistryDefId FROM cfg.PermitGroup AS g))
              ORDER BY CASE WHEN EXISTS (SELECT 1 FROM doc.PermitSegment AS s WITH (FORCESEEK)
                                          WHERE s.DocumentId = d.Id AND s.TableDefId = nc.TableDefId AND s.ColumnDefId = nc.Id AND s.RowKey = r.RowKey
                                            AND EXISTS (SELECT s.SheetCopyId INTERSECT SELECT ti.SheetCopyId))
                            THEN 0 ELSE 1 END, pc.Ordinal, pc.Id) AS rp
-- Поле дозволу шапки — лише для таблиць БЕЗ колонки дозволу рядка: з історією, інакше перше за порядком.
OUTER APPLY (SELECT TOP (1) hf.Id AS HeaderFieldDefId, hv.ValueRegistryEntryId
               FROM doc.DocumentHeaderValue AS hv
               JOIN cfg.HeaderFieldDef AS hf ON hf.Id = hv.HeaderFieldDefId AND hf.IsDeleted = 0
              WHERE rp.ColumnDefId IS NULL AND hv.DocumentId = d.Id AND hv.IsEmpty = 0 AND hv.ValueRegistryEntryId IS NOT NULL
                AND (hf.LookupRegistryDefId IN (SELECT t.HeaderRegistryDefId FROM cfg.PermitTypeDef AS t WHERE t.Status = 1)
                     OR hf.LookupRegistryDefId IN (SELECT g.RegistryDefId FROM cfg.PermitGroup AS g))
              ORDER BY CASE WHEN EXISTS (SELECT 1 FROM doc.PermitSegment AS s WITH (FORCESEEK)
                                          WHERE s.DocumentId = d.Id AND s.HeaderFieldDefId = hf.Id) THEN 0 ELSE 1 END,
                       hf.Ordinal, hf.Id) AS hp
-- F229: the month whose permit counts. In a year layout the permit column belongs to one month (rpt.fn_OtherMonthOwns, asked for the whole year: the
-- first month it gives), and a permit left in another month is on no page. NULL: each month has a permit of its own.
OUTER APPLY (SELECT MIN(own.PeriodKey) AS MonthKey
               FROM rpt.fn_OtherMonthOwns(td.LayoutKind, p.PeriodKind, ti.SheetCopyId, p.Id, cv.PeriodKey / 100 * 100 + 99, rp.IsMonthColumn, rp.MonthNumber) AS own
              WHERE tv.Layout = 1 AND rp.ColumnDefId IS NOT NULL) AS om
-- Базовий дозвіл: комірка дозволу того самого рядка, інакше рядка з тим самим RowKey в іншому екземплярі року (Q-17).
-- The same permit in the archive, looked for by the keys of 12-archive-tables.sql: the row's own month, then the months of the year from the last one back
-- until one has a permit. A report costs what it shows, not what the archive holds. Worked out for the whole archive at once (F249), it grew with every
-- archived year, and a report of a list of documents worked it out anew for each shown row (E09). The keys are named (FORCESEEK):
-- the steps of a row are the same on every server.
OUTER APPLY (SELECT TOP (1) oc.ValueRegistryEntryId
               FROM arc.CellValue AS oc WITH (FORCESEEK (IX_arc_CellValue_Row (PeriodKey, TableRowId, ColumnDefId)))
              WHERE oc.PeriodKey = r.PeriodKey AND oc.TableRowId = r.Id AND oc.ColumnDefId = rp.ColumnDefId AND oc.IsEmpty = 0 AND oc.ValueRegistryEntryId IS NOT NULL
                AND ISNULL(om.MonthKey, r.PeriodKey) = r.PeriodKey
              ORDER BY oc.ValueRegistryEntryId DESC) AS bo
OUTER APPLY (SELECT TOP (1) b.ValueRegistryEntryId
               FROM arc.TableInstance AS bi WITH (FORCESEEK (IX_arc_TableInstance_Document (DocumentId, TableDefId)))
               JOIN arc.TableRow AS br WITH (FORCESEEK (IX_arc_TableRow_Instance (PeriodKey, TableInstanceId, RowKey)))
                 ON br.PeriodKey = bi.PeriodKey AND br.TableInstanceId = bi.Id AND br.RowKey = r.RowKey AND br.IsDeleted = 0
               JOIN arc.CellValue AS b WITH (FORCESEEK (IX_arc_CellValue_Row (PeriodKey, TableRowId, ColumnDefId)))
                 ON b.PeriodKey = br.PeriodKey AND b.TableRowId = br.Id AND b.ColumnDefId = rp.ColumnDefId AND b.IsEmpty = 0
                                      AND b.ValueRegistryEntryId IS NOT NULL
              WHERE bo.ValueRegistryEntryId IS NULL AND bi.DocumentId = d.Id AND bi.TableDefId = td.Id AND EXISTS (SELECT bi.SheetCopyId INTERSECT SELECT ti.SheetCopyId)
                AND bi.PeriodKey BETWEEN ISNULL(om.MonthKey, cv.PeriodKey / 100 * 100) AND ISNULL(om.MonthKey, cv.PeriodKey / 100 * 100 + 99)
              ORDER BY bi.PeriodKey DESC) AS byr
CROSS APPLY (SELECT CASE WHEN rp.ColumnDefId IS NULL THEN hp.ValueRegistryEntryId ELSE ISNULL(bo.ValueRegistryEntryId, byr.ValueRegistryEntryId) END AS BaseId) AS bs
-- Дозвіл, чинний в останній день місяця/періоду (найпізніша зміна історії з ValidFrom <= AsOf).
-- F221: the changes of a row and those of the header are looked for apart, each by its key: with an OR all changes of all documents were read for a cell.
CROSS APPLY (SELECT CASE WHEN rp.ColumnDefId IS NOT NULL
             THEN (SELECT TOP (1) s.RegistryEntryId FROM doc.PermitSegment AS s WITH (FORCESEEK)
                    WHERE s.DocumentId = d.Id AND s.TableDefId = rp.NowTableId AND s.ColumnDefId = rp.NowColumnId AND s.RowKey = r.RowKey
                      AND s.ValidFrom <= dt.AsOf AND EXISTS (SELECT s.SheetCopyId INTERSECT SELECT ti.SheetCopyId)
                    ORDER BY s.ValidFrom DESC)
             ELSE (SELECT TOP (1) s.RegistryEntryId FROM doc.PermitSegment AS s WITH (FORCESEEK)
                    WHERE s.DocumentId = d.Id AND s.HeaderFieldDefId = hp.HeaderFieldDefId AND s.ValidFrom <= dt.AsOf
                    ORDER BY s.ValidFrom DESC) END AS RegistryEntryId) AS sg
-- Поділ: дозволів у місяці = 1 + змін історії з датою всередині місяця (зміна з 1-го місяць не ділить); комірку поділено,
-- коли кожна з цих частин має значення (як `PermitHistoryReader.IsSplit`).
-- F200: the parts of a calculated number divide it only while they give it exactly (`PermitHistoryReader.IsDivided`); else they are out of date and
-- the number goes whole to the permit of the last day. PartState: 1 - divided, 2 - out of date, 0 - neither. One reading of the parts, as before.
OUTER APPLY (SELECT CASE WHEN mo.MonthStart IS NOT NULL AND x.Spans >= 2
                         THEN (SELECT CASE WHEN COUNT(q.ValueNumeric) = x.Spans AND (cv.IsCalculated = 0 AND cd.DataType <> 6 OR SUM(q.ValueNumeric) = cv.ValueNumeric) THEN 1
                                           WHEN COUNT(q.ValueNumeric) > 0 AND (cv.IsCalculated = 1 OR cd.DataType = 6) THEN 2 ELSE 0 END
                                 FROM rpt.fn_ArchivedParts() AS q
                                WHERE q.PeriodKey = dt.MonthKey AND q.DocumentId = d.Id AND q.TableDefId = td.Id
                                  AND (q.SheetCopyId = ti.SheetCopyId OR (q.SheetCopyId IS NULL AND ti.SheetCopyId IS NULL))
                                  AND q.RowKey = r.RowKey AND q.ColumnDefId = cv.ColumnDefId AND q.PartNo <= x.Spans)
                         ELSE 0 END AS PartState, x.Spans
               FROM (SELECT 1 + CASE WHEN rp.ColumnDefId IS NOT NULL
                            THEN (SELECT COUNT(*) FROM doc.PermitSegment AS s WITH (FORCESEEK)
                                   WHERE s.DocumentId = d.Id AND s.TableDefId = rp.NowTableId AND s.ColumnDefId = rp.NowColumnId AND s.RowKey = r.RowKey
                                     AND s.ValidFrom > mo.MonthStart AND s.ValidFrom <= dt.UnitEnd AND EXISTS (SELECT s.SheetCopyId INTERSECT SELECT ti.SheetCopyId))
                            ELSE (SELECT COUNT(*) FROM doc.PermitSegment AS s WITH (FORCESEEK)
                                   WHERE s.DocumentId = d.Id AND s.HeaderFieldDefId = hp.HeaderFieldDefId
                                     AND s.ValidFrom > mo.MonthStart AND s.ValidFrom <= dt.UnitEnd) END AS Spans) AS x) AS sp
-- Частини поділеної комірки (для неподіленої — один порожній рядок OUTER APPLY: комірка цілою).
OUTER APPLY (SELECT q.PartNo, q.RegistryEntryId, q.DayFrom, q.DayTo, q.ValueNumeric
               FROM rpt.fn_ArchivedParts() AS q
              WHERE sp.PartState = 1 AND q.PeriodKey = dt.MonthKey AND q.DocumentId = d.Id AND q.TableDefId = td.Id
                AND (q.SheetCopyId = ti.SheetCopyId OR (q.SheetCopyId IS NULL AND ti.SheetCopyId IS NULL))
                AND q.RowKey = r.RowKey AND q.ColumnDefId = cv.ColumnDefId AND q.PartNo <= sp.Spans) AS pp
LEFT JOIN dic.RegistryEntry AS pe ON pe.Id = CASE WHEN sp.PartState = 1 THEN pp.RegistryEntryId ELSE COALESCE(sg.RegistryEntryId, bs.BaseId) END
LEFT JOIN cfg.RowDef          AS rwd ON rwd.TableDefId = ti.TableDefId AND rwd.RowKey = r.RowKey
LEFT JOIN rpt.fn_TotalRows() AS tot ON tot.RowDefId = rwd.Id
LEFT JOIN rpt.ColumnKind AS ck ON ck.ColumnDefId = cd.Id
LEFT JOIN rpt.fn_OwnSheetNames() AS own ON own.DocumentId = d.Id AND own.SheetDefId = sd.Id
WHERE cv.IsEmpty = 0 AND cv.ValueNumeric IS NOT NULL
  AND (rp.ColumnDefId IS NOT NULL OR hp.HeaderFieldDefId IS NOT NULL)
  AND mv.IsArchived = 1;
GO
-- The typed numbers of rpt.v_DocumentNumbersByPermit, the view reports have used so far: a formula column among its rows would change every sum that
-- does not name its column. A selection, so that the rule of the permit stands once.
CREATE OR ALTER VIEW rpt.v_DocumentCellsByPermit
AS
SELECT n.ProjectId, n.ProjectCode, n.DocumentId, n.DocumentKey, n.PeriodKey, n.SheetCode, n.SheetCopyOrdinal, n.TableCode, n.RowId, n.RowKey,
       n.ColumnCode, n.MonthNumber, n.PermitId, n.PermitCode, n.PermitSource, n.IsPart, n.PartNo, n.DayFrom, n.DayTo, n.ValueNumeric,
       n.IsCalculated, n.Status, n.IsArchived, n.RowNameL10n, n.RowParentKey, n.RowMonth, n.RowKind, n.PermitEntryCode, n.PermitNumber
  FROM rpt.v_DocumentNumbersByPermit AS n
 WHERE n.DataType IN (1, 2);
GO

-- The rule of the two views until batch 21; nothing reads it any more.
DROP FUNCTION IF EXISTS rpt.fn_CellOwner;
GO

-- R-4 (аудит 2026-11): розшифрування Id для SSRS (rpt_reader бачить лише rpt.*): записи довідників, одиниці, підписи
-- колонок опублікованих версій. Мови — ключі LocalizedText (en/ru/kz, як у сіді); логічно видалені записи довідників
-- НЕ відсіюються (на них можуть посилатися старі комірки), а віддаються колонкою IsDeleted.
-- F248: a name is asked whether it is JSON, here and in every view: a text that is none stops the whole statement, not one row. Such a name is empty,
-- its code stands beside it (ReportNameJsonGuardTests).
CREATE OR ALTER VIEW rpt.v_RegistryEntry
AS
SELECT e.Id AS EntryId, d.Code AS RegistryCode, e.Code AS EntryCode,
       JSON_VALUE(CASE WHEN ISJSON(e.DisplayL10n) = 1 THEN e.DisplayL10n END, N'$.en') AS Name_en,
       JSON_VALUE(CASE WHEN ISJSON(e.DisplayL10n) = 1 THEN e.DisplayL10n END, N'$.ru') AS Name_ru,
       JSON_VALUE(CASE WHEN ISJSON(e.DisplayL10n) = 1 THEN e.DisplayL10n END, N'$.kz') AS Name_kz,
       e.ParentEntryId, e.ValidFrom, e.ValidTo, e.IsActive, e.IsDeleted, CAST(NULL AS int) AS ProjectId, CAST(NULL AS nvarchar(64)) AS ProjectCode
  FROM dic.RegistryEntry AS e
  JOIN cfg.RegistryDef   AS d ON d.Id = e.RegistryDefId;
GO
CREATE OR ALTER VIEW rpt.v_Unit
AS
SELECT u.Id AS UnitId, u.Code AS UnitCode,
       JSON_VALUE(CASE WHEN ISJSON(u.SymbolL10n) = 1 THEN u.SymbolL10n END, N'$.en') AS Symbol_en,
       JSON_VALUE(CASE WHEN ISJSON(u.SymbolL10n) = 1 THEN u.SymbolL10n END, N'$.ru') AS Symbol_ru,
       JSON_VALUE(CASE WHEN ISJSON(u.SymbolL10n) = 1 THEN u.SymbolL10n END, N'$.kz') AS Symbol_kz,
       JSON_VALUE(CASE WHEN ISJSON(u.NameL10n) = 1 THEN u.NameL10n END, N'$.en') AS Name_en,
       JSON_VALUE(CASE WHEN ISJSON(u.NameL10n) = 1 THEN u.NameL10n END, N'$.ru') AS Name_ru,
       JSON_VALUE(CASE WHEN ISJSON(u.NameL10n) = 1 THEN u.NameL10n END, N'$.kz') AS Name_kz, CAST(NULL AS int) AS ProjectId, CAST(NULL AS nvarchar(64)) AS ProjectCode
  FROM uom.Unit AS u;
GO
CREATE OR ALTER VIEW rpt.v_TemplateColumn
AS
SELECT t.Code AS TemplateCode, tv.[Version] AS TemplateVersion, sd.Code AS SheetCode, td.Code AS TableCode,
       cd.Code AS ColumnCode, cd.DataType, cd.Ordinal, cd.LookupRegistryDefId, cd.UnitId,
       JSON_VALUE(CASE WHEN ISJSON(sd.NameL10n) = 1 THEN sd.NameL10n END, N'$.en') AS SheetName_en,
       JSON_VALUE(CASE WHEN ISJSON(sd.NameL10n) = 1 THEN sd.NameL10n END, N'$.ru') AS SheetName_ru,
       JSON_VALUE(CASE WHEN ISJSON(sd.NameL10n) = 1 THEN sd.NameL10n END, N'$.kz') AS SheetName_kz,
       JSON_VALUE(CASE WHEN ISJSON(cd.HeaderL10n) = 1 THEN cd.HeaderL10n END, N'$.en') AS Header_en,
       JSON_VALUE(CASE WHEN ISJSON(cd.HeaderL10n) = 1 THEN cd.HeaderL10n END, N'$.ru') AS Header_ru,
       JSON_VALUE(CASE WHEN ISJSON(cd.HeaderL10n) = 1 THEN cd.HeaderL10n END, N'$.kz') AS Header_kz,
       pr.Id AS ProjectId, pr.Code AS ProjectCode   -- рядок на проєкт, до якого привʼязано версію; NULL — версія без проєкту
  FROM cfg.ColumnDef       AS cd
  JOIN cfg.TableDef        AS td ON td.Id = cd.TableDefId AND td.IsDeleted = 0
  JOIN cfg.SheetDef        AS sd ON sd.Id = td.SheetDefId AND sd.IsDeleted = 0
  JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId AND tv.Status IN (1, 2)
  JOIN cfg.Template        AS t  ON t.Id = tv.TemplateId
  LEFT JOIN (SELECT x1.TemplateVersionId, x1.ProjectId FROM doc.ProjectTemplateVersion AS x1
             UNION SELECT x2.CurrentTemplateVersionId, x2.ProjectId FROM doc.ProjectTemplate AS x2
              WHERE x2.CurrentTemplateVersionId IS NOT NULL) AS pv ON pv.TemplateVersionId = tv.Id
  LEFT JOIN doc.Project    AS pr ON pr.Id = pv.ProjectId
 WHERE cd.IsDeleted = 0;
GO

-- F170: the names of the states and kinds the views give as a number or a code, in every active language. One row for each value and language:
-- join by Kind and Value (or Code, where the view gives a code) and one Language. The names are the texts of the application, so a text changed
-- there is changed here, and a new language needs no change of this view. RptNameViewTests holds the values against the enums of the application.
CREATE OR ALTER VIEW rpt.v_StateName
AS
SELECT CAST(s.Kind AS nvarchar(20)) AS Kind, CAST(s.Value AS tinyint) AS Value, CAST(s.Code AS nvarchar(20)) AS Code, l.Language,
       CAST(COALESCE(NULLIF(own.Value, N''), NULLIF(def.Value, N''), s.Code) AS nvarchar(4000)) AS Name,
       CAST(NULL AS int) AS ProjectId, CAST(NULL AS nvarchar(64)) AS ProjectCode
  FROM (VALUES
        (N'Sheet', 0, N'Draft', N'status.sheet.Draft'), (N'Sheet', 1, N'Submitted', N'status.sheet.Submitted'),
        (N'Sheet', 2, N'Approved', N'status.sheet.Approved'), (N'Sheet', 3, N'Rejected', N'status.sheet.Rejected'),
        (N'Period', 0, N'Scheduled', N'status.period.Scheduled'), (N'Period', 1, N'Open', N'status.period.Open'),
        (N'Period', 2, N'Grace', N'status.period.Grace'), (N'Period', 3, N'Closed', N'status.period.Closed'),
        (N'Project', 0, N'Draft', N'status.project.Draft'), (N'Project', 1, N'Active', N'status.project.Active'),
        (N'Project', 4, N'Archived', N'status.project.Archived'),
        (N'Version', 0, N'Draft', N'status.version.Draft'), (N'Version', 1, N'Published', N'status.version.Published'),
        (N'Version', 2, N'Deprecated', N'status.version.Deprecated'),
        -- By the code: a permit is a draft, not started, active or expired on the day the report asks about (_PermitStatus of a dataset).
        (N'Permit', NULL, N'Draft', N'permits.state.Draft'), (N'Permit', NULL, N'Active', N'permits.state.Active'),
        (N'Permit', NULL, N'Expired', N'permits.state.Expired'), (N'Permit', NULL, N'NotStarted', N'permits.state.NotStarted'),
        (N'RowKind', 0, N'Group', N'enum.rowKind.Group'), (N'RowKind', 1, N'Item', N'enum.rowKind.Item'),
        (N'RowKind', 2, N'Balance', N'enum.rowKind.Balance'), (N'RowKind', 3, N'Note', N'enum.rowKind.Note'),
        (N'RowKind', 4, N'Header', N'enum.rowKind.Header'), (N'RowKind', NULL, N'Total', N'enum.rowKind.Total'),
        (N'ResultKind', 0, N'Output', N'enum.resultKind.Output'), (N'ResultKind', 1, N'Intermediate', N'enum.resultKind.Intermediate'),
        (N'ColumnKind', NULL, N'Month', N'enum.columnKind.Month'), (N'ColumnKind', NULL, N'YearOfMonths', N'enum.columnKind.YearOfMonths'),
        (N'ColumnKind', NULL, N'Common', N'enum.columnKind.Common')) AS s (Kind, Value, Code, TextKey)
  JOIN rpt.fn_Languages() AS l ON l.IsActive = 1
  LEFT JOIN sys_ecr.UiString AS own ON own.[Key] = s.TextKey AND own.LanguageCode = l.Language
  LEFT JOIN sys_ecr.UiString AS def ON def.[Key] = s.TextKey AND def.LanguageCode = l.DefaultLanguage;
GO

-- The four views of names are the same for all projects, so ProjectId and ProjectCode are NULL, as in rpt.v_Unit.
-- F170: names in every active language, one row for each record and language: join by Id and one Language. Deleted records too, as in
-- rpt.v_RegistryEntry: an old document may still point at one.
CREATE OR ALTER VIEW rpt.v_RegistryEntryName
AS
SELECT e.Id, l.Language, n.Name,
       CAST(NULL AS int) AS ProjectId, CAST(NULL AS nvarchar(64)) AS ProjectCode
  FROM dic.RegistryEntry AS e
  JOIN rpt.fn_Languages() AS l ON l.IsActive = 1
 CROSS APPLY rpt.fn_NameIn(e.DisplayL10n, e.Code, l.Language, l.DefaultLanguage) AS n;
GO
CREATE OR ALTER VIEW rpt.v_UnitName
AS
SELECT u.Id, l.Language, n.Name,
       CAST(NULL AS int) AS ProjectId, CAST(NULL AS nvarchar(64)) AS ProjectCode
  FROM uom.Unit AS u
  JOIN rpt.fn_Languages() AS l ON l.IsActive = 1
 CROSS APPLY rpt.fn_NameIn(u.NameL10n, u.Code, l.Language, l.DefaultLanguage) AS n;
GO

-- F170: what a column is, in words: one row for each version, column and language, NOT for each project, so a join by version, sheet, table,
-- column and one language never doubles a sum (rpt.v_TemplateColumn has a row for each project). MonthViewColumn - the name of the column in the
-- view with a row for each month (_m, _mm).
CREATE OR ALTER VIEW rpt.v_ColumnName
AS
SELECT t.Code AS TemplateCode, tv.[Version] AS TemplateVersion, sd.Code AS SheetCode, td.Code AS TableCode, cd.Code AS ColumnCode, l.Language,
       (SELECT n.Name FROM rpt.fn_NameIn(sd.NameL10n, sd.Code, l.Language, l.DefaultLanguage) AS n) AS SheetName,
       (SELECT n.Name FROM rpt.fn_NameIn(td.NameL10n, td.Code, l.Language, l.DefaultLanguage) AS n) AS TableName,
       (SELECT n.Name FROM cfg.ColumnHeaderGroupDef AS g CROSS APPLY rpt.fn_NameIn(g.HeaderL10n, g.Code, l.Language, l.DefaultLanguage) AS n
         WHERE g.Id = cd.HeaderGroupId) AS GroupName,
       (SELECT n.Name FROM rpt.fn_NameIn(cd.HeaderL10n, cd.Code, l.Language, l.DefaultLanguage) AS n) AS Header,
       CASE WHEN cd.IsMonthColumn = 1 THEN cd.MonthNumber END AS MonthNumber,
       CASE WHEN cd.IsMonthColumn = 1 AND cd.MonthNumber BETWEEN 1 AND 12 THEN
            (SELECT mv.Name + CASE WHEN EXISTS (SELECT 1 FROM cfg.ColumnDef AS s WHERE s.TableDefId = cd.TableDefId AND s.IsDeleted = 0 AND s.Code = mv.Name) THEN N'_M' ELSE N'' END
               FROM (SELECT CASE WHEN LEN(cd.Code) > 4 AND RIGHT(cd.Code, 4) = N'_M' + RIGHT(N'0' + CAST(cd.MonthNumber AS nvarchar(3)), 2) THEN LEFT(cd.Code, LEN(cd.Code) - 4)
                                 ELSE (SELECT f.Family FROM rpt.fn_MonthFamilies(cd.TableDefId) AS f WHERE f.ColumnDefId = cd.Id) END AS Name) AS mv) END AS MonthViewColumn,
       ck.Kind AS ColumnKind,
       u.Code AS UnitCode,
       (SELECT n.Name FROM rpt.fn_NameIn(u.NameL10n, u.Code, l.Language, l.DefaultLanguage) AS n) AS UnitName,
       rg.Code AS RegistryCode,
       (SELECT n.Name FROM rpt.fn_NameIn(rg.NameL10n, rg.Code, l.Language, l.DefaultLanguage) AS n) AS RegistryName,
       CAST(NULL AS int) AS ProjectId, CAST(NULL AS nvarchar(64)) AS ProjectCode
  FROM cfg.ColumnDef       AS cd
  JOIN cfg.TableDef        AS td ON td.Id = cd.TableDefId AND td.IsDeleted = 0
  JOIN cfg.SheetDef        AS sd ON sd.Id = td.SheetDefId AND sd.IsDeleted = 0
  JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId AND tv.Status IN (1, 2)
  JOIN cfg.Template        AS t  ON t.Id = tv.TemplateId
  JOIN rpt.fn_Languages()  AS l  ON l.IsActive = 1
  LEFT JOIN uom.Unit       AS u  ON u.Id = cd.UnitId
  LEFT JOIN cfg.RegistryDef AS rg ON rg.Id = cd.LookupRegistryDefId
  LEFT JOIN rpt.ColumnKind AS ck ON ck.ColumnDefId = cd.Id
 WHERE cd.IsDeleted = 0;
GO

-- ══ P-1124-3 (D-609, людина 24.11): результати розрахунків і методології для SSRS ══════════════════════════════
-- «зауваж що дані розрахунків методологія тощо мають бути доступні для ssrs». Зрізи звітності прибрано; що раніше SSRS міг
-- отримати лише через зріз (результати методологій), тепер — сирими вʼюхами, як і комірки документів (рішення 30.09: сирі
-- дані, групує й фільтрує SSRS). Розшифровки Id — тут-таки (коди проєкту, документа, методології, одиниці), щоб звіт не
-- потребував доступу поза `rpt` (роль `rpt_reader` нижче бачить лише цю схему).
-- ⚠ Контракт D-53: колонки лише ДОДАЮТЬСЯ в кінець; склад і типи стереже RptContractTests (Infrastructure.Tests).
-- ⚠ Статуси — КОЛОНКА з числом і назвою, не фільтр: Status/State/Kind як у доменних енумах (TemplateVersionStatus
-- 0 Draft/1 Published/2 Deprecated; MethodologyEngine 0 Formulas/1 Script; PeriodState 0 Scheduled/1 Open/2 Grace/3 Closed;
-- ProjectStatus 0 Draft/1 Active/4 Archived; CalculationResultKind 0 Output/1 Intermediate).
-- ⚠ Результати й проблеми розрахунку — лише АКТУАЛЬНИХ прогонів (`calc.CalculationRun.Status = N'Current'`): заміщені прогони
-- — історія, і звіт, що підсумовує всі, порахував би кожне число стільки разів, скільки його перераховували. Архівні
-- (`arc.*`) результатів не мають — архівація переносить комірки, а не результати методологій.
CREATE OR ALTER VIEW rpt.v_Project
AS
SELECT p.Id AS ProjectId, p.Code AS ProjectCode,
       JSON_VALUE(CASE WHEN ISJSON(p.NameL10n) = 1 THEN p.NameL10n END, N'$.en') AS Name_en,
       JSON_VALUE(CASE WHEN ISJSON(p.NameL10n) = 1 THEN p.NameL10n END, N'$.ru') AS Name_ru,
       JSON_VALUE(CASE WHEN ISJSON(p.NameL10n) = 1 THEN p.NameL10n END, N'$.kz') AS Name_kz,
       p.[Year], p.PeriodStart, p.PeriodEnd, p.TimeZoneId,
       p.Status,
       CASE p.Status WHEN 0 THEN N'Draft' WHEN 1 THEN N'Active' WHEN 4 THEN N'Archived' END AS StatusName
  FROM doc.Project AS p;
GO
CREATE OR ALTER VIEW rpt.v_Period
AS
SELECT pr.Id AS ProjectId, pr.Code AS ProjectCode, pe.PeriodKey, pe.Sequence, pe.PeriodStart, pe.PeriodEnd,
       pe.State,
       CASE pe.State WHEN 0 THEN N'Scheduled' WHEN 1 THEN N'Open' WHEN 2 THEN N'Grace' WHEN 3 THEN N'Closed' END AS StateName
  FROM doc.Period  AS pe
  JOIN doc.Project AS pr ON pr.Id = pe.ProjectId;
GO
CREATE OR ALTER VIEW rpt.v_Document
AS
SELECT d.Id AS DocumentId, d.BusinessKey AS DocumentKey,
       JSON_VALUE(CASE WHEN ISJSON(d.NameL10n) = 1 THEN d.NameL10n END, N'$.en') AS Name_en,
       JSON_VALUE(CASE WHEN ISJSON(d.NameL10n) = 1 THEN d.NameL10n END, N'$.ru') AS Name_ru,
       JSON_VALUE(CASE WHEN ISJSON(d.NameL10n) = 1 THEN d.NameL10n END, N'$.kz') AS Name_kz,
       pr.Id AS ProjectId, pr.Code AS ProjectCode, t.Code AS TemplateCode, d.CreatedAt, d.ModifiedAt
  FROM doc.Document     AS d
  JOIN doc.Project      AS pr ON pr.Id = d.ProjectId
  LEFT JOIN cfg.Template AS t ON t.Id = d.TemplateId;
GO
CREATE OR ALTER VIEW rpt.v_MethodologyVersion
AS
SELECT m.Id AS MethodologyId, m.Code AS MethodologyCode,
       JSON_VALUE(CASE WHEN ISJSON(m.NameL10n) = 1 THEN m.NameL10n END, N'$.en') AS Name_en,
       JSON_VALUE(CASE WHEN ISJSON(m.NameL10n) = 1 THEN m.NameL10n END, N'$.ru') AS Name_ru,
       JSON_VALUE(CASE WHEN ISJSON(m.NameL10n) = 1 THEN m.NameL10n END, N'$.kz') AS Name_kz,
       m.[Group] AS MethodologyGroup, m.IsActive,
       mv.Id AS MethodologyVersionId, mv.[Version], mv.EffectiveFrom, mv.PublishedAt,
       mv.Status,
       CASE mv.Status WHEN 0 THEN N'Draft' WHEN 1 THEN N'Published' WHEN 2 THEN N'Deprecated' END AS StatusName,
       mv.Engine,
       CASE mv.Engine WHEN 0 THEN N'Formulas' WHEN 1 THEN N'Script' END AS EngineName,
       -- Остання опублікована версія методології (найпізніша дата дії, далі найбільший Id). Яка версія діяла в КОНКРЕТНОМУ
       -- періоді, видно з результатів: rpt.v_CalculationResult.MethodologyVersionId.
       CAST(CASE WHEN mv.Status = 1 AND mv.Id = (SELECT TOP (1) l.Id
                                                   FROM calc.MethodologyVersion AS l
                                                  WHERE l.MethodologyId = mv.MethodologyId AND l.Status = 1
                                                  ORDER BY l.EffectiveFrom DESC, l.Id DESC)
                 THEN 1 ELSE 0 END AS bit) AS IsLatestPublished,
       -- Проєкти методології: через активні привʼязки до таблиць (cfg.CalculationBinding) шаблонів, привʼязаних до проєкту;
       -- рядок на проєкт, NULL — методологія без привʼязки до проєкту.
       pr.Id AS ProjectId, pr.Code AS ProjectCode
  FROM calc.MethodologyVersion AS mv
  JOIN calc.Methodology        AS m ON m.Id = mv.MethodologyId
  LEFT JOIN (SELECT DISTINCT cb.MethodologyId, pv.ProjectId
               FROM cfg.CalculationBinding AS cb
               JOIN cfg.TableDef AS td ON td.Id = cb.TableDefId
               JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
               JOIN (SELECT x1.TemplateVersionId, x1.ProjectId FROM doc.ProjectTemplateVersion AS x1
                     UNION SELECT x2.CurrentTemplateVersionId, x2.ProjectId FROM doc.ProjectTemplate AS x2
                      WHERE x2.CurrentTemplateVersionId IS NOT NULL) AS pv ON pv.TemplateVersionId = sd.TemplateVersionId
              WHERE cb.IsActive = 1) AS mp ON mp.MethodologyId = m.Id
  LEFT JOIN doc.Project        AS pr ON pr.Id = mp.ProjectId;
GO
CREATE OR ALTER VIEW rpt.v_MethodologyOutput
AS
SELECT mv.MethodologyId, m.Code AS MethodologyCode, mo.MethodologyVersionId, mv.[Version] AS MethodologyVersion,
       mo.Code AS OutputCode, mo.Ordinal, mo.IsPerSubstance, mo.UnitId, u.Code AS UnitCode,
       pr.Id AS ProjectId, pr.Code AS ProjectCode   -- проєкти методології, як у rpt.v_MethodologyVersion; NULL — без привʼязки
  FROM calc.MethodologyOutput  AS mo
  JOIN calc.MethodologyVersion AS mv ON mv.Id = mo.MethodologyVersionId
  JOIN calc.Methodology        AS m  ON m.Id = mv.MethodologyId
  JOIN uom.Unit                AS u  ON u.Id = mo.UnitId
  LEFT JOIN (SELECT DISTINCT cb.MethodologyId, pv.ProjectId
               FROM cfg.CalculationBinding AS cb
               JOIN cfg.TableDef AS td ON td.Id = cb.TableDefId
               JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
               JOIN (SELECT x1.TemplateVersionId, x1.ProjectId FROM doc.ProjectTemplateVersion AS x1
                     UNION SELECT x2.CurrentTemplateVersionId, x2.ProjectId FROM doc.ProjectTemplate AS x2
                      WHERE x2.CurrentTemplateVersionId IS NOT NULL) AS pv ON pv.TemplateVersionId = sd.TemplateVersionId
              WHERE cb.IsActive = 1) AS mp ON mp.MethodologyId = mv.MethodologyId
  LEFT JOIN doc.Project        AS pr ON pr.Id = mp.ProjectId;
GO
-- R4: the rows hidden in approved months (wf.ApprovedHiddenRow), hot and archived. Their results and statuses are no part of the month.
-- A table that is filled once per query, on purpose: written into the views, the same condition was worked out again for every result
-- (240 000 reads for 120 000 results with NOTHING hidden). This way the cost follows the number of hidden rows.
-- The index has a name of its own: a PRIMARY KEY here gets a new one from the server at every update, and the schema would differ each time.
CREATE OR ALTER FUNCTION rpt.fn_HiddenRows ()
RETURNS @hidden TABLE (PeriodKey int NOT NULL, TableInstanceId bigint NOT NULL, RowKey nvarchar(100) NOT NULL,
                       INDEX IX_HiddenRows UNIQUE CLUSTERED (PeriodKey, TableInstanceId, RowKey))
AS
BEGIN
    INSERT @hidden (PeriodKey, TableInstanceId, RowKey)
    SELECT r.PeriodKey, r.TableInstanceId, r.RowKey
      FROM wf.ApprovedHiddenRow AS h
      JOIN wf.ApprovalState     AS a ON a.Id = h.ApprovalStateId
      JOIN doc.TableRow         AS r ON r.PeriodKey = a.PeriodKey AND r.Id = h.TableRowId
    UNION
    SELECT r.PeriodKey, r.TableInstanceId, r.RowKey
      FROM wf.ApprovedHiddenRow AS h
      JOIN wf.ApprovalState     AS a ON a.Id = h.ApprovalStateId
      JOIN arc.TableRow         AS r ON r.PeriodKey = a.PeriodKey AND r.Id = h.TableRowId;
    RETURN;
END;
GO
-- ✎ F-11 (рішення власника 17.12): гарячі результати заархівованого періоду прибирає arc.usp_ArchiveYear (після порядкової
-- звірки зі знімком), тож джерело — «чинні» arc.v_CalcResultEff / arc.v_CalcRunEff (12-archive-tables.sql): період із маркером
-- знімка — arc.*, інакше живі calc.*, як і в архівних гілках згенерованих вʼюх. Колонки й рядки живого періоду ті самі;
-- RunFinishedAt — з calc.CalculationRun (прогони не переносяться).
-- F05, F200: the month a result of a row belongs to where a year layout keeps the table once (as in rpt.v_DocumentNumbersByPermit; YearNumbers in C#): the
-- month of the row. There it is divided, and the last day of that month says whose it is. No row: the month of the result.
CREATE OR ALTER FUNCTION rpt.fn_MonthOfRow (
    @YearLayoutKind tinyint, @PeriodKind tinyint, @SheetCopyId bigint, @ProjectId int, @TableDefId int, @RowKey nvarchar(100), @PeriodKey int)
RETURNS TABLE
AS
RETURN
SELECT ofr.PeriodKey, ofr.PeriodStart, ofr.PeriodEnd
  FROM cfg.RowDef AS mr
 CROSS APPLY (SELECT CASE WHEN mr.MonthNumber IS NOT NULL OR mr.ParentRowDefId IS NULL THEN mr.MonthNumber
                          ELSE (SELECT rmo.MonthNumber FROM rpt.fn_MonthUnder(mr.ParentRowDefId) AS rmo) END AS MonthNumber) AS mu
  JOIN doc.Period AS ofr ON ofr.ProjectId = @ProjectId AND ofr.PeriodKey = @PeriodKey / 100 * 100 + mu.MonthNumber
 WHERE @YearLayoutKind = 3 AND @PeriodKind = 0 AND @SheetCopyId IS NULL
   AND mr.TableDefId = @TableDefId AND mr.RowKey = @RowKey AND mr.IsDeleted = 0;
GO

-- F309: the tables a stable view of a table reads: those of its code in all versions and, as in rpt.usp_GenerateStableViews (R-2), those a move gave
-- another code, by the renames of the project (ProjectId 0: for every project) and as far as they lead. YearLayoutKind: the layout in a year template.
-- YearReadAs: how a table of a year sheet is read (rpt.fn_YearTables, ReadAs), found here once: a data set asks it for every row of every month.
-- A table filled once per query, on purpose, as rpt.fn_PermitColumnsNow. ⚠ A version where a new table took the old code has two tables here: the one
-- that has the code goes first (IsNamed), for the view does not say which of them a row is of.
CREATE OR ALTER FUNCTION rpt.fn_TablesOfName (@TemplateCode nvarchar(100), @SheetCode nvarchar(100), @TableCode nvarchar(100))
RETURNS @table TABLE (ProjectId int NOT NULL, TemplateVersionId int NOT NULL, TableDefId int NOT NULL, TemplateVersion nvarchar(20) NOT NULL,
                      SheetCode nvarchar(64) NOT NULL, TableCode nvarchar(64) NOT NULL, YearLayoutKind tinyint NULL, IsNamed bit NOT NULL, YearReadAs tinyint NULL,
                      INDEX IX_TablesOfName UNIQUE CLUSTERED (ProjectId, TemplateVersionId, TableDefId))
AS
BEGIN
    DECLARE @name TABLE (ProjectId int NOT NULL, SheetCode nvarchar(64) NOT NULL, TableCode nvarchar(64) NOT NULL, PRIMARY KEY (ProjectId, SheetCode, TableCode));
    INSERT INTO @name (ProjectId, SheetCode, TableCode) VALUES (0, @SheetCode, @TableCode);

    -- The renames that gave a table of this template another code, each both ways.
    DECLARE @pair TABLE (ProjectId int NOT NULL, OneSheet nvarchar(64) NOT NULL, OneTable nvarchar(64) NOT NULL, OtherSheet nvarchar(64) NOT NULL,
                         OtherTable nvarchar(64) NOT NULL);
    IF EXISTS (SELECT 1 FROM cfg.ColumnRename)
        INSERT INTO @pair (ProjectId, OneSheet, OneTable, OtherSheet, OtherTable)
        SELECT DISTINCT o.ProjectId, y.OneSheet, y.OneTable, y.OtherSheet, y.OtherTable
          FROM cfg.Template AS t
          JOIN cfg.TemplateVersion AS vf ON vf.TemplateId = t.Id AND vf.[Status] IN (1, 2)
          JOIN cfg.SheetDef AS sf ON sf.TemplateVersionId = vf.Id AND sf.IsDeleted = 0
          JOIN cfg.TableDef AS tf ON tf.SheetDefId = sf.Id AND tf.IsDeleted = 0
          JOIN cfg.ColumnDef AS cf ON cf.TableDefId = tf.Id
          JOIN cfg.ColumnRename AS r ON r.FromColumnDefId = cf.Id
          JOIN cfg.ColumnDef AS ct ON ct.Id = r.ToColumnDefId
          JOIN cfg.TableDef AS tt ON tt.Id = ct.TableDefId AND tt.IsDeleted = 0
          JOIN cfg.SheetDef AS st ON st.Id = tt.SheetDefId AND st.IsDeleted = 0
          JOIN cfg.TemplateVersion AS vt ON vt.Id = st.TemplateVersionId AND vt.TemplateId = t.Id AND vt.[Status] IN (1, 2)
         CROSS APPLY (SELECT 0 AS ProjectId WHERE r.IsLegacyGlobal = 1
                      UNION ALL
                      SELECT b.ProjectId FROM cfg.ColumnRenameProject AS b
                       WHERE r.IsLegacyGlobal = 0 AND b.FromColumnDefId = r.FromColumnDefId AND b.ToColumnDefId = r.ToColumnDefId) AS o
         CROSS APPLY (VALUES (sf.Code, tf.Code, st.Code, tt.Code), (st.Code, tt.Code, sf.Code, tf.Code)) AS y (OneSheet, OneTable, OtherSheet, OtherTable)
         WHERE t.Code = @TemplateCode AND (sf.Code <> st.Code OR tf.Code <> tt.Code);
    -- A project goes on from the names for everybody, with its own renames and with those.
    DECLARE @found int = CASE WHEN EXISTS (SELECT 1 FROM @pair) THEN 1 ELSE 0 END;
    WHILE @found > 0
    BEGIN
        INSERT INTO @name (ProjectId, SheetCode, TableCode)
        SELECT DISTINCT w.ProjectId, q.OtherSheet, q.OtherTable
          FROM (SELECT 0 AS ProjectId UNION SELECT x.ProjectId FROM @pair AS x) AS w
          JOIN @name AS n ON n.ProjectId IN (0, w.ProjectId)
          JOIN @pair AS q ON q.ProjectId IN (0, w.ProjectId) AND q.OneSheet = n.SheetCode AND q.OneTable = n.TableCode
         WHERE w.ProjectId IN (n.ProjectId, q.ProjectId)   -- a name for everybody is not found once more for a project
           AND NOT EXISTS (SELECT 1 FROM @name AS z WHERE z.ProjectId IN (0, w.ProjectId) AND z.SheetCode = q.OtherSheet AND z.TableCode = q.OtherTable);
        SET @found = @@ROWCOUNT;
    END

    INSERT INTO @table (ProjectId, TemplateVersionId, TableDefId, TemplateVersion, SheetCode, TableCode, YearLayoutKind, IsNamed, YearReadAs)
    SELECT n.ProjectId, tv.Id, td.Id, tv.[Version], sd.Code, td.Code, CASE WHEN tv.Layout = 1 THEN td.LayoutKind END,
           CASE WHEN n.SheetCode = @SheetCode AND n.TableCode = @TableCode THEN 1 ELSE 0 END, yt.ReadAs
      FROM @name AS n
      JOIN cfg.Template AS t ON t.Code = @TemplateCode
      JOIN cfg.TemplateVersion AS tv ON tv.TemplateId = t.Id AND tv.[Status] IN (1, 2)
      JOIN cfg.SheetDef AS sd ON sd.TemplateVersionId = tv.Id AND sd.Code = n.SheetCode AND sd.IsDeleted = 0
      JOIN cfg.TableDef AS td ON td.SheetDefId = sd.Id AND td.Code = n.TableCode AND td.IsDeleted = 0
      LEFT JOIN rpt.fn_YearTables() AS yt ON yt.TableDefId = td.Id;
    RETURN;
END;
GO
-- F326: the columns of these tables, each under every name a stable view gives it (its aliases there): its own code (IsOwn) and those a move gave it, by
-- the same renames. Without renames the own codes only. For what is made of a view (17-rpt-datasets.sql), not for a report to ask.
CREATE OR ALTER FUNCTION rpt.fn_ColumnsOfName (@TemplateCode nvarchar(100), @SheetCode nvarchar(100), @TableCode nvarchar(100))
RETURNS @column TABLE (ProjectId int NOT NULL, TableDefId int NOT NULL, ColumnDefId int NOT NULL, Name nvarchar(64) NOT NULL, IsOwn bit NOT NULL,
                       INDEX IX_ColumnsOfName UNIQUE CLUSTERED (ColumnDefId, Name, ProjectId))   -- its own name, see rpt.fn_HiddenRows
AS
BEGIN
    INSERT INTO @column (ProjectId, TableDefId, ColumnDefId, Name, IsOwn)
    SELECT o.ProjectId, o.TableDefId, cd.Id, cd.Code, 1
      FROM rpt.fn_TablesOfName(@TemplateCode, @SheetCode, @TableCode) AS o
      JOIN cfg.ColumnDef AS cd ON cd.TableDefId = o.TableDefId AND cd.IsDeleted = 0;

    DECLARE @pair TABLE (ProjectId int NOT NULL, OneCode nvarchar(64) NOT NULL, OtherCode nvarchar(64) NOT NULL);
    INSERT INTO @pair (ProjectId, OneCode, OtherCode)
    SELECT DISTINCT o.ProjectId, y.OneCode, y.OtherCode
      FROM cfg.ColumnRename AS r
     -- A rename for everybody holds in the tables that only a project has under this name, too.
     CROSS APPLY (SELECT s.ProjectId FROM (SELECT DISTINCT x.ProjectId FROM @column AS x) AS s WHERE r.IsLegacyGlobal = 1
                  UNION ALL
                  SELECT b.ProjectId FROM cfg.ColumnRenameProject AS b
                   WHERE r.IsLegacyGlobal = 0 AND b.FromColumnDefId = r.FromColumnDefId AND b.ToColumnDefId = r.ToColumnDefId) AS o
      JOIN @column AS f ON f.ColumnDefId = r.FromColumnDefId AND f.ProjectId IN (0, o.ProjectId)
      JOIN @column AS t ON t.ColumnDefId = r.ToColumnDefId AND t.ProjectId IN (0, o.ProjectId)
     CROSS APPLY (VALUES (f.Name, t.Name), (t.Name, f.Name)) AS y (OneCode, OtherCode)
     WHERE f.Name <> t.Name AND (r.IsLegacyGlobal = 0 OR o.ProjectId IN (f.ProjectId, t.ProjectId));
    DECLARE @found int = @@ROWCOUNT;
    WHILE @found > 0
    BEGIN
        INSERT INTO @column (ProjectId, TableDefId, ColumnDefId, Name, IsOwn)
        SELECT DISTINCT w.ProjectId, c.TableDefId, c.ColumnDefId, q.OtherCode, 0
          FROM (SELECT DISTINCT x.ProjectId FROM @pair AS x) AS w
          JOIN @column AS c ON c.ProjectId IN (0, w.ProjectId)
          JOIN @pair AS q ON q.ProjectId IN (0, w.ProjectId) AND q.OneCode = c.Name
         WHERE w.ProjectId IN (c.ProjectId, q.ProjectId)
           AND NOT EXISTS (SELECT 1 FROM @column AS z WHERE z.ColumnDefId = c.ColumnDefId AND z.Name = q.OtherCode AND z.ProjectId IN (0, w.ProjectId));
        SET @found = @@ROWCOUNT;
    END
    RETURN;
END;
GO
-- F309: the two rules above for a reader that knows its table by codes, not by keys: a data set (17-rpt-datasets.sql). @TemplateVersion - that of the
-- row, NULL when the row does not say it (then that of today).
-- The end of the month of a row in a year sheet with its months in rows; no line: the row has no such month.
CREATE OR ALTER FUNCTION rpt.fn_MonthOfRowByCode (
    @ProjectId int, @TemplateCode nvarchar(100), @TemplateVersion nvarchar(20), @SheetCode nvarchar(100), @TableCode nvarchar(100),
    @RowKey nvarchar(100), @SheetCopyOrdinal smallint, @PeriodKey int)
RETURNS TABLE
AS
RETURN
SELECT TOP (1) m.PeriodEnd
  FROM doc.Project AS p
  JOIN cfg.Template AS t ON t.Code = @TemplateCode
  LEFT JOIN doc.ProjectTemplate AS pt ON pt.ProjectId = p.Id AND pt.TemplateId = t.Id
  JOIN rpt.fn_TablesOfName(@TemplateCode, @SheetCode, @TableCode) AS o
    ON o.ProjectId IN (0, @ProjectId)
   AND (o.TemplateVersion = @TemplateVersion OR (@TemplateVersion IS NULL AND o.TemplateVersionId = COALESCE(pt.CurrentTemplateVersionId, p.TemplateVersionId)))
 CROSS APPLY rpt.fn_MonthOfRow(o.YearLayoutKind, p.PeriodKind, CASE WHEN @SheetCopyOrdinal > 1 THEN CAST(@SheetCopyOrdinal AS bigint) END, @ProjectId, o.TableDefId, @RowKey, @PeriodKey) AS m
 WHERE p.Id = @ProjectId
 ORDER BY o.IsNamed DESC, o.TableDefId;
GO
-- The permit a change of the row gave it by a day; no line: there is no change up to that day, the permit written in the row counts. The view has the
-- column under every code it ever had, whatever the code of the table, so the code is looked for in all these tables: as the version of the row means
-- it first, then that of today, then the others.
-- The changes are found first and the names asked only for them (that is what the condition on s inside the apply is for): most rows have none.
CREATE OR ALTER FUNCTION rpt.fn_PermitChangeByCode (
    @ProjectId int, @DocumentId bigint, @TemplateCode nvarchar(100), @TemplateVersion nvarchar(20), @SheetCode nvarchar(100), @TableCode nvarchar(100),
    @ColumnCode nvarchar(128), @RowKey nvarchar(100), @SheetCopyOrdinal smallint, @AsOf date)
RETURNS TABLE
AS
RETURN
SELECT TOP (1) s.RegistryEntryId
  FROM doc.PermitSegment AS s
 CROSS APPLY (SELECT TOP (1) nc.TableDefId, nc.Id AS ColumnDefId
          FROM doc.Project AS p
          JOIN cfg.Template AS t ON t.Code = @TemplateCode
          LEFT JOIN doc.ProjectTemplate AS pt ON pt.ProjectId = p.Id AND pt.TemplateId = t.Id
         CROSS APPLY (SELECT COALESCE(pt.CurrentTemplateVersionId, p.TemplateVersionId) AS VersionId) AS n
          JOIN rpt.fn_TablesOfName(@TemplateCode, @SheetCode, @TableCode) AS o ON o.ProjectId IN (0, @ProjectId)
          JOIN cfg.ColumnDef AS pc ON pc.TableDefId = o.TableDefId AND pc.Code = @ColumnCode AND pc.DataType = 5 AND pc.IsDeleted = 0
         CROSS APPLY rpt.fn_TableNow(n.VersionId, o.TemplateVersionId, o.TableDefId, o.SheetCode, o.TableCode) AS nt
         CROSS APPLY rpt.fn_PermitColumnNow(p.Id, o.TableDefId, nt.TableDefId, pc.Id, pc.Code) AS nc
         WHERE p.Id = @ProjectId AND s.ColumnDefId IS NOT NULL
         ORDER BY CASE WHEN o.TemplateVersion = @TemplateVersion THEN 0 WHEN o.TemplateVersionId = n.VersionId THEN 1 WHEN nc.Id IS NOT NULL THEN 2 ELSE 3 END,
                  o.IsNamed DESC, o.TemplateVersionId DESC, o.TableDefId) AS o
  LEFT JOIN doc.DocumentSheet AS ds ON ds.Id = s.SheetCopyId
 WHERE s.DocumentId = @DocumentId AND s.RowKey = @RowKey AND s.TableDefId = o.TableDefId AND s.ColumnDefId = o.ColumnDefId
   AND s.ValidFrom <= @AsOf AND COALESCE(ds.CopyOrdinal, 1) = @SheetCopyOrdinal
 ORDER BY s.ValidFrom DESC;
GO

-- F171: the permit a result of a row belongs to: the one in force on the last day of the period, by the rule of rpt.v_DocumentNumbersByPermit for a
-- column without a month. The permit column of the row, else (a table without one) the permit field of the header; the latest change up to that day,
-- else the permit written in the row, else the one the row has in another month of the year. One row at most. This function gives the changes, the
-- header and the row in doc.*; rpt.fn_PermitOfYear gives the other months in doc.*; the rows in arc.* are looked for by the
-- view, by the keys of 12-archive-tables.sql. PermitId empty with a ColumnDefId says that the row is to be looked for there.
-- A report asks this for each result, so every step is a search by key: the changes of a row and those of the header apart (with an OR all changes
-- of the document were read each time), and the copies compared by INTERSECT (NULL is the original). The row first, then its cell, each under its own
-- TOP (1), here and in rpt.fn_PermitOfYear: as one join the server, with old statistics, read the cells of the whole table for each result.
-- FORCESEEK for the same reason: a table of changes that its statistics call small was read whole for each result; both indexes hold these conditions.
-- The permit column is found by IX_ColumnDef_TableLookup (migration SP01): without an index that has all it needs the server read the columns of every
-- template for each result (565 rows), and a list of the permit columns filled once per query was read whole for each result as well.
CREATE OR ALTER FUNCTION rpt.fn_PermitOfRow (
    @ProjectId int, @DocumentId bigint, @TableDefId int, @SheetCopyId bigint, @TableInstanceId bigint, @RowKey nvarchar(100), @PeriodKey int,
    @NowTableDefId int,   -- where the changes lie: rpt.fn_TableNow
    @YearLayoutKind tinyint, @PeriodKind tinyint)   -- F229: the kind of a table of a year layout, NULL in every other layout
RETURNS TABLE
AS
RETURN
SELECT TOP (1) CASE WHEN sg.RegistryEntryId IS NOT NULL THEN sg.RegistryEntryId WHEN rp.ColumnDefId IS NULL THEN hp.ValueRegistryEntryId ELSE bo.ValueRegistryEntryId END AS PermitId,
       CAST(CASE WHEN rp.ColumnDefId IS NOT NULL THEN N'row' ELSE N'header' END AS nvarchar(6)) AS PermitSource, rp.ColumnDefId, om.MonthKey AS OwnerMonth,
       rp.NowTableId, rp.NowColumnId, hp.HeaderFieldDefId   -- where the changes of the permit lie, for rpt.fn_PartsOfResult
  FROM (SELECT ISNULL((SELECT ofr.PeriodEnd FROM rpt.fn_MonthOfRow(@YearLayoutKind, @PeriodKind, @SheetCopyId, @ProjectId, @TableDefId, @RowKey, @PeriodKey) AS ofr),
                      ISNULL((SELECT per.PeriodEnd FROM doc.Period AS per WHERE per.ProjectId = @ProjectId AND per.PeriodKey = @PeriodKey),   -- not COALESCE: it looks twice
                             CASE WHEN @PeriodKey % 100 BETWEEN 1 AND 12 THEN EOMONTH(DATEFROMPARTS(@PeriodKey / 100, @PeriodKey % 100, 1)) END)) AS AsOf) AS dt
 OUTER APPLY (SELECT TOP (1) pc.Id AS ColumnDefId, nc.Id AS NowColumnId, nc.TableDefId AS NowTableId, pc.IsMonthColumn, pc.MonthNumber
                FROM cfg.ColumnDef AS pc WITH (FORCESEEK (IX_ColumnDef_TableLookup (TableDefId, DataType, IsDeleted)))
               CROSS APPLY rpt.fn_PermitColumnNow(@ProjectId, @TableDefId, @NowTableDefId, pc.Id, pc.Code) AS nc
               WHERE pc.TableDefId = @TableDefId AND pc.DataType = 5 AND pc.IsDeleted = 0
                 AND (pc.LookupRegistryDefId IN (SELECT t.HeaderRegistryDefId FROM cfg.PermitTypeDef AS t WHERE t.Status = 1)
                      OR pc.LookupRegistryDefId IN (SELECT g.RegistryDefId FROM cfg.PermitGroup AS g))
               ORDER BY CASE WHEN EXISTS (SELECT 1 FROM doc.PermitSegment AS s WITH (FORCESEEK)
                                           WHERE s.DocumentId = @DocumentId AND s.TableDefId = nc.TableDefId AND s.ColumnDefId = nc.Id AND s.RowKey = @RowKey
                                             AND EXISTS (SELECT s.SheetCopyId INTERSECT SELECT @SheetCopyId))
                             THEN 0 ELSE 1 END, pc.Ordinal, pc.Id) AS rp
 OUTER APPLY (SELECT TOP (1) hf.Id AS HeaderFieldDefId, hv.ValueRegistryEntryId
                FROM doc.DocumentHeaderValue AS hv
                JOIN cfg.HeaderFieldDef AS hf ON hf.Id = hv.HeaderFieldDefId AND hf.IsDeleted = 0
               WHERE rp.ColumnDefId IS NULL AND hv.DocumentId = @DocumentId AND hv.IsEmpty = 0 AND hv.ValueRegistryEntryId IS NOT NULL
                 AND (hf.LookupRegistryDefId IN (SELECT t.HeaderRegistryDefId FROM cfg.PermitTypeDef AS t WHERE t.Status = 1)
                      OR hf.LookupRegistryDefId IN (SELECT g.RegistryDefId FROM cfg.PermitGroup AS g))
               ORDER BY CASE WHEN EXISTS (SELECT 1 FROM doc.PermitSegment AS s WITH (FORCESEEK) WHERE s.DocumentId = @DocumentId AND s.HeaderFieldDefId = hf.Id) THEN 0 ELSE 1 END,
                        hf.Ordinal, hf.Id) AS hp
 CROSS APPLY (SELECT CASE WHEN rp.ColumnDefId IS NOT NULL
              THEN (SELECT TOP (1) s.RegistryEntryId FROM doc.PermitSegment AS s WITH (FORCESEEK)
                     WHERE s.DocumentId = @DocumentId AND s.TableDefId = rp.NowTableId AND s.ColumnDefId = rp.NowColumnId AND s.RowKey = @RowKey
                       AND s.ValidFrom <= dt.AsOf AND EXISTS (SELECT s.SheetCopyId INTERSECT SELECT @SheetCopyId)
                     ORDER BY s.ValidFrom DESC)
              ELSE (SELECT TOP (1) s.RegistryEntryId FROM doc.PermitSegment AS s WITH (FORCESEEK)
                     WHERE s.DocumentId = @DocumentId AND s.HeaderFieldDefId = hp.HeaderFieldDefId AND s.ValidFrom <= dt.AsOf
                     ORDER BY s.ValidFrom DESC) END AS RegistryEntryId) AS sg
 OUTER APPLY (SELECT MIN(own.PeriodKey) AS MonthKey
                FROM rpt.fn_OtherMonthOwns(@YearLayoutKind, @PeriodKind, @SheetCopyId, @ProjectId, @PeriodKey / 100 * 100 + 99, rp.IsMonthColumn, rp.MonthNumber) AS own
               WHERE rp.ColumnDefId IS NOT NULL) AS om
 OUTER APPLY (SELECT TOP (1) k.ValueRegistryEntryId
                FROM doc.TableRow AS w WITH (FORCESEEK (UQ_TableRow_Key (PeriodKey, TableInstanceId, RowKey)))
               CROSS APPLY (SELECT TOP (1) c.ValueRegistryEntryId
                              FROM doc.CellValue AS c
                             WHERE c.PeriodKey = w.PeriodKey AND c.TableRowId = w.Id AND c.ColumnDefId = rp.ColumnDefId
                               AND c.IsEmpty = 0 AND c.ValueRegistryEntryId IS NOT NULL) AS k
               WHERE sg.RegistryEntryId IS NULL AND w.PeriodKey = @PeriodKey AND w.TableInstanceId = @TableInstanceId AND w.RowKey = @RowKey AND w.IsDeleted = 0
                 AND ISNULL(om.MonthKey, @PeriodKey) = @PeriodKey) AS bo
 WHERE @TableDefId IS NOT NULL AND (rp.ColumnDefId IS NOT NULL OR hp.HeaderFieldDefId IS NOT NULL);
GO
-- Of an older version: rpt.fn_PermitColumns has no reader any more.
DROP FUNCTION IF EXISTS rpt.fn_PermitColumns;
GO
-- F171: the permit the row has in the latest other month of the year that lies in doc.*, a search by key in each month: the month and the record in
-- one number (month * 4294967296 + record), so that it can be compared with the latest month in the archive.
CREATE OR ALTER FUNCTION rpt.fn_PermitOfYear (
    @ProjectId int, @DocumentId bigint, @TableDefId int, @SheetCopyId bigint, @RowKey nvarchar(100), @PeriodKey int, @ColumnDefId int,
    @OwnerMonth int)   -- F229: the only month whose permit counts (year layout); NULL: any
RETURNS TABLE
AS
RETURN
SELECT TOP (1) y.PeriodKey * CAST(4294967296 AS bigint) + b.ValueRegistryEntryId AS MonthAndPermit
  FROM doc.Period AS y
 CROSS APPLY (SELECT TOP (1) q.ValueRegistryEntryId
                FROM doc.TableInstance AS i
               CROSS APPLY (SELECT TOP (1) k.ValueRegistryEntryId
                              FROM doc.TableRow AS w WITH (FORCESEEK (UQ_TableRow_Key (PeriodKey, TableInstanceId, RowKey)))
                             CROSS APPLY (SELECT TOP (1) c.ValueRegistryEntryId
                                            FROM doc.CellValue AS c
                                           WHERE c.PeriodKey = w.PeriodKey AND c.TableRowId = w.Id AND c.ColumnDefId = @ColumnDefId
                                             AND c.IsEmpty = 0 AND c.ValueRegistryEntryId IS NOT NULL) AS k
                             WHERE w.PeriodKey = i.PeriodKey AND w.TableInstanceId = i.Id AND w.RowKey = @RowKey AND w.IsDeleted = 0) AS q
               WHERE i.PeriodKey = y.PeriodKey AND i.DocumentId = @DocumentId AND i.TableDefId = @TableDefId
                 AND EXISTS (SELECT i.SheetCopyId INTERSECT SELECT @SheetCopyId)) AS b
 WHERE @ColumnDefId IS NOT NULL AND y.ProjectId = @ProjectId AND y.PeriodKey <> @PeriodKey
   AND y.PeriodKey BETWEEN ISNULL(@OwnerMonth, @PeriodKey / 100 * 100) AND ISNULL(@OwnerMonth, @PeriodKey / 100 * 100 + 99)
 ORDER BY y.PeriodKey DESC;
GO
-- F169: where a result stands (columns at the end). The instance of the table the run read gives the table, the sheet, its copy and the approval of
-- exactly that sheet: SheetCopyOrdinal and Status as in rpt.v_DocumentCells, the names in every language. A result written before the
-- instance was stored (D-401) has none of it, Status included: NULL means "not known", never "a draft".
-- Every added join finds one row at most, and the server can see it (a key or a grouping): it leaves out the joins of columns a report does not ask for.
CREATE OR ALTER VIEW rpt.v_CalculationResult
AS
SELECT cr.Id AS ResultId, run.ProjectId, pr.Code AS ProjectCode, cr.DocumentId, d.BusinessKey AS DocumentKey,
       cr.PeriodKey, mv.MethodologyId, m.Code AS MethodologyCode, cr.MethodologyVersionId, mv.[Version] AS MethodologyVersion,
       cr.OutputCode, cr.SourceRowKey, cr.SubstanceEntryId, cr.Value, cr.UnitId, u.Code AS UnitCode,
       cr.Kind,
       CASE cr.Kind WHEN 0 THEN N'Output' WHEN 1 THEN N'Intermediate' END AS KindName,
       cr.CalculationRunId, hr.FinishedAt AS RunFinishedAt,
       cr.TableInstanceId,
       sd.Code AS SheetCode, nm.SheetNames AS SheetNameL10n,
       td.Code AS TableCode, nm.TableNames AS TableNameL10n,
       CASE WHEN td.Id IS NOT NULL THEN CAST(ISNULL((SELECT x.CopyOrdinal FROM doc.DocumentSheet AS x WITH (FORCESEEK)
                                                      WHERE x.Id = COALESCE(ti.SheetCopyId, ta.SheetCopyId) AND cr.Id <> 0), 1) AS smallint) END AS SheetCopyOrdinal,
       CASE WHEN td.Id IS NOT NULL THEN CAST(COALESCE(a.Status, 0) AS tinyint) END AS Status,
       nm.RowNames AS RowNameL10n,
       nm.SubstanceCode, nm.SubstanceNames AS SubstanceNameL10n,
       CAST(ISNULL((SELECT TOP (1) 1 FROM rpt.fn_ArchivedMonths() AS am WHERE am.ProjectId = run.ProjectId AND am.PeriodKey = cr.PeriodKey AND cr.Id <> 0), 0)
            AS bit) AS IsArchived,
       tv.WorkflowMode AS _WorkflowMode,   -- 1: a template without approval, its Status stays 0 (as in rpt.v_DocumentCells)
       pm.PermitId, nm.PermitCode AS PermitEntryCode,
       ISNULL((SELECT TOP (1) pno.PermitNumber FROM rpt.fn_PermitNumbers(pm.PermitId) AS pno WHERE cr.Id <> 0 ORDER BY pno.PermitNumber DESC), nm.PermitCode) AS PermitNumber, pm.PermitSource,
       td.Id AS _TableDefId, COALESCE(ti.SheetCopyId, ta.SheetCopyId) AS _SheetCopyId   -- the place of the result, for rpt.v_CalculationResultByPermit
  FROM arc.v_CalcResultEff     AS cr
  JOIN arc.v_CalcRunEff        AS run ON run.Id = cr.CalculationRunId AND run.Status = N'Current'
  LEFT JOIN calc.CalculationRun AS hr ON hr.Id = cr.CalculationRunId
  JOIN doc.Project             AS pr  ON pr.Id = run.ProjectId
  JOIN doc.Document            AS d   ON d.Id = cr.DocumentId
  JOIN calc.MethodologyVersion AS mv  ON mv.Id = cr.MethodologyVersionId
  JOIN calc.Methodology        AS m   ON m.Id = mv.MethodologyId
  JOIN uom.Unit                AS u   ON u.Id = cr.UnitId
  -- The place of a result is looked for by key, a step at a time (cr.Id <> 0: see the names below). Joined, the server could read the instances and the
  -- tables of all documents for a report of one.
 OUTER APPLY (SELECT TOP (1) x.TableDefId, x.SheetCopyId FROM doc.TableInstance AS x WITH (FORCESEEK (1 (PeriodKey, Id)))
               WHERE x.PeriodKey = cr.PeriodKey AND x.Id = cr.TableInstanceId AND cr.Id <> 0) AS ti
  -- The same instance in the archive; a month under way between the two stands in both, with the same table and copy.
  LEFT JOIN (SELECT x.PeriodKey, x.Id, MAX(x.TableDefId) AS TableDefId, MAX(x.SheetCopyId) AS SheetCopyId
               FROM arc.TableInstance AS x GROUP BY x.PeriodKey, x.Id) AS ta ON ta.PeriodKey = cr.PeriodKey AND ta.Id = cr.TableInstanceId
 OUTER APPLY (SELECT TOP (1) x.Id, x.Code, x.SheetDefId, x.LayoutKind FROM cfg.TableDef AS x WITH (FORCESEEK)
               WHERE x.Id = COALESCE(ti.TableDefId, ta.TableDefId) AND cr.Id <> 0) AS td
 OUTER APPLY (SELECT TOP (1) x.Code, x.TemplateVersionId FROM cfg.SheetDef AS x WITH (FORCESEEK) WHERE x.Id = td.SheetDefId AND cr.Id <> 0) AS sd
 OUTER APPLY (SELECT TOP (1) x.Id, x.WorkflowMode, x.Layout FROM cfg.TemplateVersion AS x WITH (FORCESEEK) WHERE x.Id = sd.TemplateVersionId AND cr.Id <> 0) AS tv
  LEFT JOIN (SELECT s.DocumentId, s.SheetDefId, s.PeriodKey, ISNULL(s.SheetCopyId, 0) AS SheetCopyKey, MAX(s.Status) AS Status
               FROM wf.ApprovalState AS s GROUP BY s.DocumentId, s.SheetDefId, s.PeriodKey, ISNULL(s.SheetCopyId, 0)) AS a
         ON a.DocumentId = cr.DocumentId AND a.SheetDefId = td.SheetDefId AND a.PeriodKey = cr.PeriodKey
        AND a.SheetCopyKey = COALESCE(ti.SheetCopyId, ta.SheetCopyId, 0)
  -- F171: a calculated number is not divided, it belongs whole to the permit of the last day.
  LEFT JOIN doc.ProjectTemplate AS pt ON pt.ProjectId = pr.Id AND pt.TemplateId = d.TemplateId
 OUTER APPLY rpt.fn_TableNowOfResult(COALESCE(pt.CurrentTemplateVersionId, pr.TemplateVersionId), tv.Id, td.Id, sd.Code, td.Code, cr.Id) AS nt
 OUTER APPLY rpt.fn_PermitOfRow(run.ProjectId, cr.DocumentId, td.Id, COALESCE(ti.SheetCopyId, ta.SheetCopyId), cr.TableInstanceId, cr.SourceRowKey, cr.PeriodKey, nt.TableDefId,
                                CASE WHEN tv.Layout = 1 THEN td.LayoutKind END, pr.PeriodKind) AS pw
  -- The rows in the archive, looked for by the keys of 12-archive-tables.sql as in rpt.v_DocumentNumbersByPermit: the month itself, then the months of the
  -- year from the last one back until one has a permit. Worked out for the whole archive, a report reserved memory for all of it.
 OUTER APPLY (SELECT TOP (1) c.ValueRegistryEntryId
                FROM arc.TableRow AS w WITH (FORCESEEK (IX_arc_TableRow_Instance (PeriodKey, TableInstanceId, RowKey)))
                JOIN arc.CellValue AS c WITH (FORCESEEK (IX_arc_CellValue_Row (PeriodKey, TableRowId, ColumnDefId)))
                  ON c.PeriodKey = w.PeriodKey AND c.TableRowId = w.Id AND c.ColumnDefId = pw.ColumnDefId AND c.IsEmpty = 0
                                       AND c.ValueRegistryEntryId IS NOT NULL
               WHERE pw.PermitId IS NULL AND w.PeriodKey = cr.PeriodKey AND w.TableInstanceId = cr.TableInstanceId AND w.RowKey = cr.SourceRowKey AND w.IsDeleted = 0
                 AND ISNULL(pw.OwnerMonth, cr.PeriodKey) = cr.PeriodKey
               ORDER BY c.ValueRegistryEntryId DESC) AS bo
 OUTER APPLY (SELECT TOP (1) i.PeriodKey * CAST(4294967296 AS bigint) + c.ValueRegistryEntryId AS MonthAndPermit
                FROM arc.TableInstance AS i WITH (FORCESEEK (IX_arc_TableInstance_Document (DocumentId, TableDefId)))
                JOIN arc.TableRow AS w WITH (FORCESEEK (IX_arc_TableRow_Instance (PeriodKey, TableInstanceId, RowKey)))
                  ON w.PeriodKey = i.PeriodKey AND w.TableInstanceId = i.Id AND w.RowKey = cr.SourceRowKey AND w.IsDeleted = 0
                JOIN arc.CellValue AS c WITH (FORCESEEK (IX_arc_CellValue_Row (PeriodKey, TableRowId, ColumnDefId)))
                  ON c.PeriodKey = w.PeriodKey AND c.TableRowId = w.Id AND c.ColumnDefId = pw.ColumnDefId AND c.IsEmpty = 0
                                       AND c.ValueRegistryEntryId IS NOT NULL
               WHERE pw.PermitId IS NULL AND bo.ValueRegistryEntryId IS NULL AND i.DocumentId = cr.DocumentId AND i.TableDefId = td.Id
                 AND EXISTS (SELECT i.SheetCopyId INTERSECT SELECT COALESCE(ti.SheetCopyId, ta.SheetCopyId))
                 AND i.PeriodKey BETWEEN ISNULL(pw.OwnerMonth, cr.PeriodKey / 100 * 100) AND ISNULL(pw.OwnerMonth, cr.PeriodKey / 100 * 100 + 99)
               ORDER BY i.PeriodKey DESC) AS byr
 OUTER APPLY rpt.fn_PermitOfYear(run.ProjectId, cr.DocumentId, td.Id, COALESCE(ti.SheetCopyId, ta.SheetCopyId), cr.SourceRowKey, cr.PeriodKey,
                                 CASE WHEN pw.PermitId IS NULL AND bo.ValueRegistryEntryId IS NULL THEN pw.ColumnDefId END, pw.OwnerMonth) AS yl
 CROSS APPLY (SELECT CASE WHEN pw.PermitId IS NOT NULL THEN pw.PermitId WHEN bo.ValueRegistryEntryId IS NOT NULL THEN bo.ValueRegistryEntryId
                          ELSE CAST(CASE WHEN yl.MonthAndPermit IS NULL OR byr.MonthAndPermit > yl.MonthAndPermit THEN byr.MonthAndPermit
                                         ELSE yl.MonthAndPermit END % 4294967296 AS int) END AS PermitId, pw.PermitSource) AS pm
  -- The names come last, one search by key each (FORCESEEK: left to choose, the server read a small table whole for each result).
  -- Joined, they went through every sort and hash on the way, and the server reserved memory for the longest
  -- name each of them may have: 1.5 GB for a report of a thousand results that used 5 MB. A sort alone, to have equal keys side by side for a lookup,
  -- asked for 150 MB, however few rows it held; a lookup that also asks for the result (cr.Id <> 0, always true) is of no two rows, and no sort is made.
  -- Two lookups ask for it because of that: the sheet copy and the table of today. For each of them the server sorted all results in batch mode, 36 columns
  -- wide: 130 and 160 MB for a thousand rows, 356 MB for a year of one document beside a hundred thousand results. The names below do not ask: a report of
  -- one document makes no sort for them, and a name found once is kept for the next result with the same key. Asked with the result, each was looked for
  -- again: 35 to 50 % more time. A report of all documents still sorts its rows for them: 40,000 expected rows, 659 MB, with 5,600 results 20 MB.
 OUTER APPLY (SELECT TOP (1) ISNULL((SELECT own.Names FROM rpt.fn_OwnSheetName(cr.DocumentId, td.SheetDefId) AS own),
                                    (SELECT x.NameL10n FROM cfg.SheetDef AS x WITH (FORCESEEK) WHERE x.Id = td.SheetDefId)) AS SheetNames,   -- not COALESCE: it looks twice
                     (SELECT x.NameL10n FROM cfg.TableDef AS x WITH (FORCESEEK) WHERE x.Id = td.Id) AS TableNames,
                     (SELECT x.LabelL10n FROM cfg.RowDef AS x WITH (FORCESEEK (UQ_RowDef (TableDefId, RowKey))) WHERE x.TableDefId = td.Id AND x.RowKey = cr.SourceRowKey) AS RowNames,
                     (SELECT x.DisplayL10n FROM dic.RegistryEntry AS x WITH (FORCESEEK) WHERE x.Id = cr.SubstanceEntryId) AS SubstanceNames,
                     (SELECT x.Code FROM dic.RegistryEntry AS x WITH (FORCESEEK) WHERE x.Id = cr.SubstanceEntryId) AS SubstanceCode,
                     (SELECT x.Code FROM dic.RegistryEntry AS x WITH (FORCESEEK) WHERE x.Id = pm.PermitId) AS PermitCode) AS nm
 -- R4: a row hidden in an approved month is no part of it, and neither are its numbers; shown again, it has them back.
 WHERE NOT EXISTS (SELECT 1 FROM rpt.fn_HiddenRows() AS h
                    WHERE h.PeriodKey = cr.PeriodKey AND h.TableInstanceId = cr.TableInstanceId AND h.RowKey = cr.SourceRowKey);
GO

-- F200: the parts of the numbers methodologies give. A result is asked for its parts, never the parts of the whole database gathered: a report of one month
-- reads what divides its own results, however many cells other documents have divided. IX_CellPermitPart_Result has only the parts that name a
-- methodology, in doc.* and in arc.*: with nothing divided it is empty and costs nothing. FORCESEEK: with old statistics the parts of all documents were
-- read. Both places are looked in, because a transfer takes the months of the periods: the parts of a month column in a project of quarters or of years lie
-- under the month of the column, and may stay in doc.* when the instance is in the archive. Place keeps apart the copies of a transfer under way.
CREATE OR ALTER FUNCTION rpt.fn_StoredParts (
    @DocumentId bigint, @TableDefId int, @SheetCopyId bigint, @RowKey nvarchar(100), @PeriodKey int, @MethodologyId int, @OutputCode nvarchar(64), @SubstanceEntryId int)
RETURNS TABLE
AS
RETURN
SELECT CAST(0 AS tinyint) AS Place, q.PeriodKey, q.ColumnDefId, q.PartNo, q.RegistryEntryId, q.DayFrom, q.DayTo, q.ValueNumeric
  FROM doc.CellPermitPart AS q WITH (FORCESEEK (IX_CellPermitPart_Result (DocumentId, RowKey)))
 WHERE q.DocumentId = @DocumentId AND q.RowKey = @RowKey AND q.PeriodKey BETWEEN @PeriodKey / 100 * 100 AND @PeriodKey / 100 * 100 + 99
   AND q.TableDefId = @TableDefId AND EXISTS (SELECT q.SheetCopyId INTERSECT SELECT @SheetCopyId)
   AND q.MethodologyId = @MethodologyId AND q.OutputCode = @OutputCode AND EXISTS (SELECT q.SubstanceEntryId INTERSECT SELECT @SubstanceEntryId)
   AND q.MethodologyId IS NOT NULL AND q.ValueNumeric IS NOT NULL
UNION ALL
SELECT CAST(1 AS tinyint) AS Place, q.PeriodKey, q.ColumnDefId, q.PartNo, q.RegistryEntryId, q.DayFrom, q.DayTo, q.ValueNumeric
  FROM arc.CellPermitPart AS q WITH (FORCESEEK (IX_arc_CellPermitPart_Result (DocumentId, RowKey)))
 WHERE q.DocumentId = @DocumentId AND q.RowKey = @RowKey AND q.PeriodKey BETWEEN @PeriodKey / 100 * 100 AND @PeriodKey / 100 * 100 + 99
   AND q.TableDefId = @TableDefId AND EXISTS (SELECT q.SheetCopyId INTERSECT SELECT @SheetCopyId)
   AND q.MethodologyId = @MethodologyId AND q.OutputCode = @OutputCode AND EXISTS (SELECT q.SubstanceEntryId INTERSECT SELECT @SubstanceEntryId)
   AND q.MethodologyId IS NOT NULL AND q.ValueNumeric IS NOT NULL;
GO

-- The parts of one result. The parts of a cell count only when there is one for each permit of its days (the month of the column, else the period) as the
-- changes lie now, as on the page (PermitHistoryReader.IsDivided), and only while they give the result. A month column stands in every month of a layout
-- that keeps it there, so the whole year is searched; in a year layout only its own month has it (rpt.fn_OtherMonthOwns). Two columns may show one result and divide it differently: the
-- first whose parts give it counts, and no result is counted twice. No row: nothing was divided. PartNo 0: parts there are, but they do not give the result.
CREATE OR ALTER FUNCTION rpt.fn_PartsOfResult (
    @ProjectId int, @DocumentId bigint, @TableDefId int, @SheetCopyId bigint, @TableInstanceId bigint, @RowKey nvarchar(100), @PeriodKey int,
    @MethodologyId int, @OutputCode nvarchar(64), @SubstanceEntryId int, @Value decimal(34,16))
RETURNS TABLE
AS
RETURN
SELECT TOP (1) WITH TIES CASE WHEN v.IsValid = 1 THEN v.PartNo ELSE CAST(0 AS tinyint) END AS PartNo, v.RegistryEntryId, v.DayFrom, v.DayTo, v.ValueNumeric
  FROM (SELECT q.Place, q.PeriodKey, q.ColumnDefId
          FROM rpt.fn_StoredParts(@DocumentId, @TableDefId, @SheetCopyId, @RowKey, @PeriodKey, @MethodologyId, @OutputCode, @SubstanceEntryId) AS q
         GROUP BY q.Place, q.PeriodKey, q.ColumnDefId) AS e
 -- TOP (1), one row there is: it keeps the server from reading the table and the project of every result before it knows of any part.
 CROSS APPLY (SELECT TOP (1) p.PeriodKind, COALESCE(pt.CurrentTemplateVersionId, p.TemplateVersionId) AS NowVersionId, tv.Id AS VersionId, tv.Layout,
                     td.LayoutKind, sd.Code AS SheetCode, td.Code AS TableCode, cd.IsMonthColumn, cd.MonthNumber,
                     COALESCE(DATEFROMPARTS(YEAR(per.PeriodStart), MONTH(per.PeriodStart), 1), mo.MonthStart) AS UnitStart,
                     EOMONTH(COALESCE(per.PeriodEnd, mo.MonthStart)) AS UnitEnd
                FROM cfg.ColumnDef       AS cd
               CROSS APPLY (SELECT CASE WHEN e.PeriodKey % 100 BETWEEN 1 AND 12 THEN DATEFROMPARTS(e.PeriodKey / 100, e.PeriodKey % 100, 1) END AS MonthStart) AS mo
                JOIN cfg.TableDef        AS td ON td.Id = @TableDefId
                JOIN cfg.SheetDef        AS sd ON sd.Id = td.SheetDefId
                JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId
                JOIN doc.Document        AS d  ON d.Id = @DocumentId
                JOIN doc.Project         AS p  ON p.Id = @ProjectId
                LEFT JOIN doc.ProjectTemplate AS pt ON pt.ProjectId = p.Id AND pt.TemplateId = d.TemplateId
                -- F05: the parts of a number a year layout keeps once lie under the month of its row, and its days are the ones divided.
               OUTER APPLY rpt.fn_MonthOfRow(CASE WHEN tv.Layout = 1 AND cd.MonthNumber IS NULL THEN td.LayoutKind END, p.PeriodKind, @SheetCopyId, @ProjectId,
                                             @TableDefId, @RowKey, @PeriodKey) AS rom
                LEFT JOIN doc.Period     AS per ON cd.MonthNumber IS NULL AND per.ProjectId = @ProjectId AND per.PeriodKey = ISNULL(rom.PeriodKey, @PeriodKey)
               WHERE cd.Id = e.ColumnDefId AND (cd.MonthNumber IS NOT NULL OR e.PeriodKey = ISNULL(rom.PeriodKey, @PeriodKey))) AS w
 OUTER APPLY rpt.fn_TableNow(w.NowVersionId, w.VersionId, @TableDefId, w.SheetCode, w.TableCode) AS nt
 CROSS APPLY rpt.fn_PermitOfRow(@ProjectId, @DocumentId, @TableDefId, @SheetCopyId, @TableInstanceId, @RowKey, @PeriodKey, nt.TableDefId,
                                CASE WHEN w.Layout = 1 THEN w.LayoutKind END, w.PeriodKind) AS pw
 CROSS APPLY (SELECT 1 + CASE WHEN pw.ColumnDefId IS NOT NULL
                              THEN (SELECT COUNT(*) FROM doc.PermitSegment AS s WITH (FORCESEEK)
                                     WHERE s.DocumentId = @DocumentId AND s.TableDefId = pw.NowTableId AND s.ColumnDefId = pw.NowColumnId AND s.RowKey = @RowKey
                                       AND s.ValidFrom > w.UnitStart AND s.ValidFrom <= w.UnitEnd AND EXISTS (SELECT s.SheetCopyId INTERSECT SELECT @SheetCopyId))
                              ELSE (SELECT COUNT(*) FROM doc.PermitSegment AS s WITH (FORCESEEK)
                                     WHERE s.DocumentId = @DocumentId AND s.HeaderFieldDefId = pw.HeaderFieldDefId
                                       AND s.ValidFrom > w.UnitStart AND s.ValidFrom <= w.UnitEnd) END AS Spans) AS sp
 CROSS APPLY (SELECT q.PartNo, q.RegistryEntryId, q.DayFrom, q.DayTo, q.ValueNumeric, ROW_NUMBER() OVER (ORDER BY q.PartNo) AS No,
                     CASE WHEN COUNT(*) OVER () = sp.Spans AND SUM(q.ValueNumeric) OVER () = @Value THEN 1 ELSE 0 END AS IsValid
                FROM rpt.fn_StoredParts(@DocumentId, @TableDefId, @SheetCopyId, @RowKey, @PeriodKey, @MethodologyId, @OutputCode, @SubstanceEntryId) AS q
               WHERE q.Place = e.Place AND q.PeriodKey = e.PeriodKey AND q.ColumnDefId = e.ColumnDefId AND q.PartNo <= sp.Spans) AS v
 WHERE sp.Spans >= 2 AND (v.IsValid = 1 OR v.No = 1)
   AND NOT (w.Layout = 1 AND CASE WHEN w.IsMonthColumn = 1 THEN ISNULL(w.MonthNumber, @PeriodKey % 100) ELSE 1 END <> @PeriodKey % 100
            AND EXISTS (SELECT 1 FROM rpt.fn_OtherMonthOwns(w.LayoutKind, w.PeriodKind, @SheetCopyId, @ProjectId, @PeriodKey, w.IsMonthColumn, w.MonthNumber) AS own))
 ORDER BY v.IsValid DESC, e.ColumnDefId, e.Place;
GO

-- F200: the results by permit, with the division a person made. The same columns as rpt.v_CalculationResult; a result divided between permits has a
-- row for each part, with the value and the permit of the part (IsPart = 1), any other one its single row. WholeValue is always the result itself:
-- never add it up over the parts. PartState as in rpt.v_DocumentNumbersByPermit: Valid, OutOfDate (the parts do not give the result any more, it is
-- whole again), None. A result is found by what it is (methodology, output, substance, row) and by its number: rpt.fn_PartsOfResult.
CREATE OR ALTER VIEW rpt.v_CalculationResultByPermit
AS
SELECT r.ResultId, r.ProjectId, r.ProjectCode, r.DocumentId, r.DocumentKey, r.PeriodKey, r.MethodologyId, r.MethodologyCode, r.MethodologyVersionId,
       r.MethodologyVersion, r.OutputCode, r.SourceRowKey, r.SubstanceEntryId,
       CASE WHEN pp.PartNo > 0 THEN pp.ValueNumeric ELSE r.Value END AS Value,
       r.UnitId, r.UnitCode, r.Kind, r.KindName, r.CalculationRunId, r.RunFinishedAt, r.TableInstanceId, r.SheetCode, r.SheetNameL10n, r.TableCode,
       r.TableNameL10n, r.SheetCopyOrdinal, r.Status, r.RowNameL10n, r.SubstanceCode, r.SubstanceNameL10n, r.IsArchived, r._WorkflowMode,
       CASE WHEN pp.PartNo > 0 THEN pp.RegistryEntryId ELSE r.PermitId END AS PermitId,
       CASE WHEN pp.PartNo > 0 THEN pe.Code ELSE r.PermitEntryCode END AS PermitEntryCode,
       CASE WHEN pp.PartNo > 0 THEN ISNULL((SELECT TOP (1) pno.PermitNumber FROM rpt.fn_PermitNumbers(pp.RegistryEntryId) AS pno WHERE r.ResultId <> 0
                                               ORDER BY pno.PermitNumber DESC), pe.Code) ELSE r.PermitNumber END AS PermitNumber,
       r.PermitSource,
       CAST(CASE WHEN pp.PartNo > 0 THEN 1 ELSE 0 END AS bit) AS IsPart, NULLIF(pp.PartNo, 0) AS PartNo,
       CASE WHEN pp.PartNo > 0 THEN pp.DayFrom END AS DayFrom, CASE WHEN pp.PartNo > 0 THEN pp.DayTo END AS DayTo,
       CASE WHEN pp.PartNo > 0 THEN N'Valid' WHEN pp.PartNo = 0 THEN N'OutOfDate' ELSE N'None' END AS PartState,
       r.Value AS WholeValue
  FROM rpt.v_CalculationResult AS r
 OUTER APPLY rpt.fn_PartsOfResult(r.ProjectId, r.DocumentId, r._TableDefId, r._SheetCopyId, r.TableInstanceId, r.SourceRowKey, r.PeriodKey, r.MethodologyId,
                                  r.OutputCode, r.SubstanceEntryId, r.Value) AS pp
 OUTER APPLY (SELECT TOP (1) x.Code FROM dic.RegistryEntry AS x WHERE pp.PartNo > 0 AND x.Id = pp.RegistryEntryId AND r.ResultId <> 0) AS pe;
GO
-- Of an older version: rpt.fn_ArchivedLeftovers has no reader any more, the permit of an archived row is looked for in the month that owns it.
DROP FUNCTION IF EXISTS rpt.fn_ArchivedLeftovers;
GO
-- ✎ integ-flert-ui (DESIGN-pi-composition-methodology §4.6): results of calculations WITHOUT a document (calc subjects,
-- e.g. the flaring types FLERT_INT_SG…): one row per output of the subject's CURRENT run of the period. Document results
-- stay in rpt.v_CalculationResult (it joins doc.Document, so subject rows never appear there, and vice versa).
-- PeriodStatus: Open | Approved (an approved period is immutable, B69).
-- ✎ project-window (етап 4d, §7.5; рішення 11-A, 23-A; рішення людини 13.12): ProjectId/ProjectCode — проєкт-ВЛАСНИК місяця
-- (rpt.fn_CalcSubjectMonthScope), і лише під новими правилами потоків (doc.Project.StreamEnforcement = 1); місяць «без
-- проєкту» під новими правилами у звіт і експорт не йде (наявний прогін лишається в історії екрана). Під старими
-- правилами — як доти: усі рядки, ProjectId/Code NULL. Довідковий потік — завжди, без коду проєкту.

-- rpt.fn_CalcSubjectMonthScope(@CalcSubjectId, @PeriodKey) — чи йде місяць суб'єкта у звіти і чий він. Рівно один рядок.
--   Власник місяця — як calc.fn_StreamOwner: ЄДИНА прив'язка, у дати проєкту якої (PeriodStart…PeriodEnd) потрапляє
--   перший день місяця. C#-відповідник — StreamOwner.WithoutProject (тотожність тримає CalcSubjectRowViewTests).
--   IsReported = 0 — лише під новими правилами: власник із StreamEnforcement = 1 ще чернетка (Status = 0), або власника
--   немає (жодна прив'язка чи кілька), а StreamEnforcement = 1 мають УСІ прив'язки суб'єкта. Довідковий потік (без
--   методології потоку й без правил методології рядка — те саме визначення, що в StreamBindingRule) — завжди 1, без проєкту.
--   ProjectId/ProjectCode — власник під новими правилами, який не чернетка; інакше NULL (старі правила, довідковий потік).
-- Інлайнова таблична функція (не скалярна): план розгортається у вʼюху й на SQL Server без інлайну скалярних UDF.
CREATE OR ALTER FUNCTION rpt.fn_CalcSubjectMonthScope(@CalcSubjectId int, @PeriodKey int)
RETURNS TABLE
AS
RETURN
SELECT CAST(CASE WHEN a.IsReference = 1 THEN 1
                 WHEN a.Owners = 1 AND a.OwnerEnforced = 1 AND a.OwnerStatus = 0 THEN 0
                 WHEN a.Owners = 1 THEN 1
                 WHEN a.Links > 0 AND a.LegacyLinks = 0 THEN 0
                 ELSE 1 END AS bit) AS IsReported,
       CASE WHEN a.IsReference = 0 AND a.Owners = 1 AND a.OwnerEnforced = 1 AND a.OwnerStatus <> 0 THEN a.OwnerId END AS ProjectId,
       CASE WHEN a.IsReference = 0 AND a.Owners = 1 AND a.OwnerEnforced = 1 AND a.OwnerStatus <> 0 THEN a.OwnerCode END AS ProjectCode
  FROM (SELECT COUNT(*) AS Links,
               COALESCE(SUM(CASE WHEN p.StreamEnforcement = 1 THEN 0 ELSE 1 END), 0) AS LegacyLinks,
               COALESCE(SUM(o.Owns), 0) AS Owners,
               MIN(CASE WHEN o.Owns = 1 THEN p.Id END) AS OwnerId,
               CAST(MIN(CASE WHEN o.Owns = 1 THEN p.Code END) AS nvarchar(64)) AS OwnerCode,
               MIN(CASE WHEN o.Owns = 1 THEN CAST(p.StreamEnforcement AS int) END) AS OwnerEnforced,
               MIN(CASE WHEN o.Owns = 1 THEN CAST(p.[Status] AS int) END) AS OwnerStatus,
               CASE WHEN EXISTS (SELECT 1 FROM calc.CalcSubject AS s
                                  WHERE s.Id = @CalcSubjectId AND s.SourceEntityId IS NOT NULL AND s.MethodologyId IS NULL
                                    AND NOT EXISTS (SELECT 1 FROM calc.CalcSubjectMethodologyRule AS r WHERE r.CalcSubjectId = s.Id))
                    THEN 1 ELSE 0 END AS IsReference
          FROM calc.CalcSubjectProject AS l
          JOIN doc.Project AS p ON p.Id = l.ProjectId
         CROSS APPLY (SELECT CASE WHEN TRY_CONVERT(date, CONVERT(char(8), (@PeriodKey * 100) + 1), 112) BETWEEN p.PeriodStart AND p.PeriodEnd
                                  THEN 1 ELSE 0 END AS Owns) AS o
         WHERE l.CalcSubjectId = @CalcSubjectId) AS a;
GO
-- ✎ sync-months-outside-project (AC-D): rpt.fn_CalcSubjectMonthState() - one row per calculated month of a calc subject; the ONE place
-- that decides whether its numbers are out of date (the views below, the screen and the approval - CalcSubjectStore.AttemptRunsAsync,
-- the integrity rule CALC_SUBJECT_FAILED_AFTER_CURRENT).
--   CurrentRunId (CurrentFinishedAt) - the run whose numbers are shown; IsApproved - the approval of the month; FailedRunId - the last FAILED run. A run REFUSED because the period was approved
--   or a newer run is current is not a failure (the shown numbers are the right ones); refusals stored before the cause code are
--   recognised by the approval time: a run cannot start in an approved period.
--   IsOutside - a stream month in none of the LINKED projects (a stream without links has no "outside"); C# - StreamOwner.OutsideProjects.
--   OutdatedReason - OutsideProjects (IsOutside and the source rows changed, i.e. the month is dirty, or the last run failed; such a
--   month is not recalculated), LastRunFailed, ChangeNotCalculated (integ-recalc-self-heal: the month is dirty and belongs to a linked
--   project - its window is closed or it is archived; the sync calculates the month when the window is open again), or NULL.
--   C# names - CalcSubjectOutdated. A stream without links is not marked: the next sync queues all its dirty months.
-- ⛔ Read it once: START from it (or from the months) and join the rows to the month, never the state to the rows. Joined to rows it is up to
-- the server: SQL Server 2022 took one month for one row and read the state again for every row (1 000 rows: 37 000 pages instead of
-- 900), 2019 did not. The guard - CalcSubjectMonthStateCostTests.
-- No GRANT of its own: rpt_reader has SELECT on the schema, the service - db_datareader.
CREATE OR ALTER FUNCTION rpt.fn_CalcSubjectMonthState ()
RETURNS TABLE
AS
RETURN
SELECT a.CalcSubjectId, a.PeriodKey, a.CurrentRunId, a.FailedRunId,
       CAST(CASE WHEN a.CurrentRunId IS NULL THEN NULL
                 WHEN o.IsOutside = 1 AND (a.FailedRunId > a.CurrentRunId OR o.IsDirty = 1) THEN N'OutsideProjects'
                 WHEN a.FailedRunId > a.CurrentRunId THEN N'LastRunFailed'
                 WHEN o.IsDirty = 1 AND EXISTS (SELECT 1 FROM calc.CalcSubjectProject AS l WHERE l.CalcSubjectId = a.CalcSubjectId)
                      THEN N'ChangeNotCalculated' END AS nvarchar(32)) AS OutdatedReason,
       CAST(o.IsOutside AS bit) AS IsOutside, a.CurrentFinishedAt, a.IsApproved
  FROM (SELECT r.CalcSubjectId, r.PeriodKey,
               MAX(CASE WHEN r.Status = N'Current' THEN r.Id END) AS CurrentRunId,
               MAX(CASE WHEN r.Status = N'Current' THEN r.FinishedAt END) AS CurrentFinishedAt,
               MAX(CASE WHEN p.Status = 1 THEN 1 ELSE 0 END) AS IsApproved,
               MAX(CASE WHEN r.Status = N'Current' THEN NULL
                        WHEN p.Status = 1 AND r.FinishedAt >= p.ApprovedAt THEN NULL
                        -- No code in the text - no JSON parsing (a summary is up to 8 KB, parsed for every failed run).
                        WHEN CHARINDEX(N'"failure"', r.ModulesProfileJson COLLATE Latin1_General_100_BIN2) = 0 THEN r.Id
                        WHEN CASE WHEN ISJSON(r.ModulesProfileJson) = 1 THEN JSON_VALUE(r.ModulesProfileJson, N'$.calcSubject.failure') END
                             IN (N'periodApproved', N'newerRunCurrent') THEN NULL
                        ELSE r.Id END) AS FailedRunId
          FROM calc.CalculationRun AS r
          LEFT JOIN calc.CalcSubjectPeriod AS p ON p.CalcSubjectId = r.CalcSubjectId AND p.PeriodKey = r.PeriodKey
         WHERE r.CalcSubjectId IS NOT NULL AND r.PeriodKey IS NOT NULL
           AND (r.Status = N'Current' OR (r.Status = N'Failed' AND r.FinishedAt IS NOT NULL))
         GROUP BY r.CalcSubjectId, r.PeriodKey) AS a
  JOIN calc.CalcSubject AS s ON s.Id = a.CalcSubjectId
 CROSS APPLY (SELECT TRY_CONVERT(date, CONVERT(char(8), (a.PeriodKey * 100) + 1), 112) AS FirstDay) AS d
 CROSS APPLY (SELECT CASE WHEN s.SourceEntityId IS NOT NULL
                           AND EXISTS (SELECT 1 FROM calc.CalcSubjectProject AS l WHERE l.CalcSubjectId = a.CalcSubjectId)
                           AND NOT EXISTS (SELECT 1 FROM calc.CalcSubjectProject AS l JOIN doc.Project AS pr ON pr.Id = l.ProjectId
                                            WHERE l.CalcSubjectId = a.CalcSubjectId
                                              AND pr.PeriodStart <= EOMONTH(d.FirstDay) AND pr.PeriodEnd >= d.FirstDay) THEN 1 ELSE 0 END AS IsOutside,
                     CASE WHEN EXISTS (SELECT 1 FROM calc.CalcSubjectSyncState AS st
                                        WHERE st.CalcSubjectId = a.CalcSubjectId
                                          AND CONCAT(',', st.DirtyPeriods, ',') LIKE CONCAT('%,', a.PeriodKey, ',%')) THEN 1 ELSE 0 END AS IsDirty) AS o;
GO
CREATE OR ALTER VIEW rpt.v_FlaringResults
AS
SELECT sc.ProjectId, sc.ProjectCode,
       ms.CalcSubjectId, s.Code AS SubjectCode, s.Name AS SubjectName, ms.PeriodKey,
       CASE ms.IsApproved WHEN 1 THEN N'Approved' ELSE N'Open' END AS PeriodStatus,
       cr.SourceRowKey, cr.OutputCode, cr.Value, cr.UnitId, u.Code AS UnitCode,
       mv.MethodologyId, m.Code AS MethodologyCode, cr.MethodologyVersionId, mv.[Version] AS MethodologyVersion,
       cr.CalculationRunId, ms.CurrentFinishedAt AS RunFinishedAt,
       ms.OutdatedReason
  -- From the months to their results: the state, the project and the approval are asked once a month (a subject has at most one current run
  -- of a month - UX_CalculationRun_Current).
  FROM rpt.fn_CalcSubjectMonthState() AS ms
 CROSS APPLY rpt.fn_CalcSubjectMonthScope(ms.CalcSubjectId, ms.PeriodKey) AS sc
  JOIN calc.CalcSubject        AS s   ON s.Id = ms.CalcSubjectId
  -- TOP keeps the order: month first, then its results by the index of the subject. As a plain join SQL Server 2022 started from the results of
  -- one month and looked the month up again for every row. The conditions on the month stand inside: the results of a month that is not
  -- reported (project-window 4d: no project under the new rules) are not read at all.
 CROSS APPLY (SELECT TOP (9223372036854775807) q.CalculationRunId, q.MethodologyVersionId, q.SourceRowKey, q.OutputCode, q.Value, q.UnitId
                FROM calc.CalculationResult AS q
               WHERE q.PeriodKey = ms.PeriodKey AND q.CalcSubjectId = ms.CalcSubjectId AND q.CalculationRunId = ms.CurrentRunId AND q.Kind = 0
                 AND sc.IsReported = 1
                 -- A shadow stream only compares its numbers with another one: in the reports its volumes would be counted twice.
                 AND s.ShadowOfId IS NULL) AS cr
  JOIN calc.MethodologyVersion AS mv  ON mv.Id = cr.MethodologyVersionId
  JOIN calc.Methodology        AS m   ON m.Id = mv.MethodologyId
  JOIN uom.Unit                AS u   ON u.Id = cr.UnitId;
GO
CREATE OR ALTER VIEW rpt.v_CalculationIssue
AS
SELECT i.Id AS IssueId, d.ProjectId, pr.Code AS ProjectCode, i.DocumentId, d.BusinessKey AS DocumentKey, i.PeriodKey,
       td.Code AS TableCode, i.SheetCopyId, i.RowKey, i.RowNumber, i.Kind, i.MethodologyId, m.Code AS MethodologyCode,
       i.ErrorCode, i.StepCode, i.AffectedCount, i.DetectedAt, i.CalculationRunId
  FROM calc.CalculationIssue AS i
  JOIN calc.CalculationRun   AS run ON run.Id = i.CalculationRunId AND run.Status = N'Current'
  JOIN doc.Document          AS d   ON d.Id = i.DocumentId
  JOIN doc.Project           AS pr  ON pr.Id = d.ProjectId
  JOIN cfg.TableDef          AS td  ON td.Id = i.TableDefId
  LEFT JOIN calc.Methodology AS m   ON m.Id = i.MethodologyId
 -- A note about a number that was given is not a problem of a row.
 WHERE i.Kind <> N'RegistryNote';
GO
-- ✎ fx-calc-issues-purge AC-3 (review L #1102): problems of calculations WITHOUT a document (calc subjects, e.g. rows the
-- methodology script rejected). rpt.v_CalculationIssue joins doc.Document and cfg.TableDef, so these rows (DocumentId and
-- TableDefId NULL, owner CalcSubjectId, cause in Reason) never appear there — here they do, like rpt.v_FlaringResults next
-- to rpt.v_CalculationResult. Rows of the subject's CURRENT run of the period, and of a Failed run NEWER than it (the last
-- attempt, e.g. every row rejected: the period keeps its previous numbers, the cause is here). RunStatus says which.
-- A subject belongs to no project (ProjectId/Code NULL). Columns are only appended at the end (D-53).
-- ✎ sync-months-outside-project (AC-D): OutdatedReason (the LAST column) - as in rpt.v_FlaringResults, for the numbers of the
-- month. Two kinds of rows about a whole month (RowKey NULL, IssueId = minus the run id: they are not calc.CalculationIssue
-- rows): RunFailed - the last attempt failed without a single rejected row (ErrorCode - the known cause, e.g.
-- sourceProjectMissing); MonthOutsideProjects - current numbers of a stream month that is in no linked project any more and whose
-- source changed. A refused run (period approved, newer run current) is not a failure and does not hide the one before it.
CREATE OR ALTER VIEW rpt.v_CalcSubjectIssue
AS
SELECT i.Id AS IssueId, CAST(NULL AS int) AS ProjectId, CAST(NULL AS nvarchar(64)) AS ProjectCode,
       i.CalcSubjectId, s.Code AS SubjectCode, s.Name AS SubjectName, i.PeriodKey, i.RowKey, i.RowNumber, i.Kind,
       i.Reason, i.MethodologyId, m.Code AS MethodologyCode, i.ErrorCode, i.StepCode, i.DetectedAt,
       i.CalculationRunId, run.Status AS RunStatus, ms.OutdatedReason
  FROM calc.CalculationIssue AS i
  JOIN calc.CalculationRun   AS run ON run.Id = i.CalculationRunId AND run.CalcSubjectId = i.CalcSubjectId
  JOIN calc.CalcSubject      AS s   ON s.Id = i.CalcSubjectId
  LEFT JOIN calc.Methodology AS m   ON m.Id = i.MethodologyId
  JOIN rpt.fn_CalcSubjectMonthState() AS ms ON ms.CalcSubjectId = i.CalcSubjectId AND ms.PeriodKey = i.PeriodKey
 WHERE i.CalcSubjectId IS NOT NULL
   AND (run.Status = N'Current' OR (run.Status = N'Failed' AND run.Id = ms.FailedRunId AND run.Id > ISNULL(ms.CurrentRunId, 0)))
UNION ALL
SELECT -run.Id, CAST(NULL AS int), CAST(NULL AS nvarchar(64)),
       ms.CalcSubjectId, s.Code, s.Name, ms.PeriodKey, NULL, 0, k.Kind,
       NULL, s.MethodologyId, m.Code,
       CAST(CASE WHEN k.Kind = N'RunFailed' AND ISJSON(run.ModulesProfileJson) = 1
                 THEN JSON_VALUE(run.ModulesProfileJson, N'$.calcSubject.failure') END AS nvarchar(64)),
       NULL, run.FinishedAt, run.Id, run.Status, ms.OutdatedReason
  FROM rpt.fn_CalcSubjectMonthState() AS ms
 CROSS APPLY (SELECT N'RunFailed' AS Kind, ms.FailedRunId AS RunId
               WHERE ms.FailedRunId > ISNULL(ms.CurrentRunId, 0)
                 AND NOT EXISTS (SELECT 1 FROM calc.CalculationIssue AS x WHERE x.CalculationRunId = ms.FailedRunId)
              UNION ALL
              SELECT N'MonthOutsideProjects', ms.CurrentRunId WHERE ms.OutdatedReason = N'OutsideProjects') AS k
  JOIN calc.CalculationRun   AS run ON run.Id = k.RunId
  JOIN calc.CalcSubject      AS s   ON s.Id = ms.CalcSubjectId
  LEFT JOIN calc.Methodology AS m   ON m.Id = s.MethodologyId;
GO
-- ✎ R3 row-active-condition F2 (AC-9, human 29.11 Q2): «Calculation status» of each row of the current run, from what the
-- run stored (calc.CalculationRowStatus) — the same source as the row inspector and the results export. Inactive rows are
-- kept (status «Not calculated — …»); a row no methodology selects (no rule) is not here (rpt.v_CalculationIssue).
-- ⛔ Join to a generated view of table <TableCode> (rows of one month; _RowId is NOT a key — a year sheet shows the anchor row
-- in every month, the run stores the month's own row):
--   month copy / wide:  s.DocumentId = v._DocumentId AND s.TableCode = N'<TableCode>' AND s.RowKey = v._RowKey
--                       AND s.SheetCopyOrdinal = v._SheetCopyOrdinal AND s.PeriodKey = v._PeriodKey
--   <view>_m (D-573):   the same, but instead of PeriodKey  s.[Year] = v._PeriodKey / 100
--                       AND s.[Month] = CASE WHEN v._Month BETWEEN 1 AND 12 THEN v._Month ELSE v._PeriodKey % 100 END
-- [Month] is the number of the period in the year, for this join. In a project of quarters 2 is April-June: the calendar month is
-- MONTH(PeriodStart) of doc.Period by ProjectId and PeriodKey.
-- The document's own current run wins over the project run (as in the results readers). No XML method (.value): it would
-- fail with Msg 1934 for a reader with QUOTED_IDENTIFIER OFF; methodology codes (EcrCode) hold nothing XML escapes.
-- ✎ P5 (project-window §10.4): the hot branch UNION ALL the archive branch - the same text with doc.TableInstance /
-- doc.TableRow -> arc.* and the runs from arc.v_CalcRunEff (the snapshot of the archived period), only the months that lie
-- in the archive (guard ReportArchiveBranchTests); IsArchived - the LAST column (0 hot, 1 archive). calc.CalculationRowStatus
-- itself is not transferred.
CREATE OR ALTER VIEW rpt.v_CalculationRowStatus
AS
SELECT d.ProjectId, pr.Code AS ProjectCode, g.DocumentId, d.BusinessKey AS DocumentKey, g.PeriodKey,
       g.PeriodKey / 100 AS [Year], CAST(g.PeriodKey % 100 AS tinyint) AS [Month],
       sd.Code AS SheetCode, td.Code AS TableCode, ti.SheetCopyId, CAST(COALESCE(dsh.CopyOrdinal, 1) AS smallint) AS SheetCopyOrdinal, g.TableInstanceId, g.RowKey, r.Id AS RowId,
       CASE WHEN g.Counted = g.Total THEN N'Calculated'
            WHEN g.Counted > 0 THEN N'Partly'
            WHEN g.Inactive = 0 THEN N'Not calculated — empty status'
            ELSE N'Not calculated — inactive' END AS CalculationStatus,
       STUFF((SELECT N', ' + m.Code
                FROM calc.CalculationRowStatus AS x
                JOIN calc.Methodology AS m ON m.Id = x.MethodologyId
               WHERE x.CalculationRunId = g.CalculationRunId AND x.TableInstanceId = g.TableInstanceId
                 AND x.RowKey = g.RowKey AND x.Reason = 0
               ORDER BY m.Code
                 FOR XML PATH('')), 1, 2, N'') AS CountedBy,
       STUFF((SELECT N', ' + m.Code + CASE x.Reason WHEN 2 THEN N' (empty status)' ELSE N' (inactive)' END
                FROM calc.CalculationRowStatus AS x
                JOIN calc.Methodology AS m ON m.Id = x.MethodologyId
               WHERE x.CalculationRunId = g.CalculationRunId AND x.TableInstanceId = g.TableInstanceId
                 AND x.RowKey = g.RowKey AND x.Reason <> 0
               ORDER BY m.Code
                 FOR XML PATH('')), 1, 2, N'') AS NotCountedBy,
       g.CalculationRunId,
       CAST(0 AS bit) AS IsArchived
  -- F321: from the document by its tables to the runs, of the document or of the whole project, of the month or of the year, and only then to the states, by
  -- the first two columns of their key. Grouped first and joined afterwards, the states of all projects were read for one. A run belongs to the project
  -- of its documents (CK_CalculationRun_Owner). TOP, all there are: it keeps the server from making a join of the grouping again.
  FROM doc.Document              AS d
  JOIN doc.Project               AS pr  ON pr.Id = d.ProjectId
  JOIN doc.TableInstance         AS ti  ON ti.DocumentId = d.Id
  JOIN calc.CalculationRun AS run ON run.ProjectId = pr.Id AND run.Status = N'Current'
                                      AND (run.PeriodKey = ti.PeriodKey OR run.PeriodKey IS NULL) AND (run.DocumentId = d.Id OR run.DocumentId IS NULL)
 CROSS APPLY (SELECT TOP (9223372036854775807) run.Id AS CalculationRunId, run.DocumentId AS RunDocumentId, d.Id AS DocumentId, ti.PeriodKey, ti.Id AS TableInstanceId, s.RowKey,
                     COUNT(*) AS Total,
                     SUM(CASE WHEN s.Reason = 0 THEN 1 ELSE 0 END) AS Counted,
                     SUM(CASE WHEN s.Reason = 1 THEN 1 ELSE 0 END) AS Inactive
                FROM calc.CalculationRowStatus AS s
               WHERE s.CalculationRunId = run.Id AND s.TableInstanceId = ti.Id AND s.PeriodKey = ti.PeriodKey
               GROUP BY s.RowKey) AS g
  LEFT JOIN rpt.fn_ArchivedMonths() AS am ON am.ProjectId = d.ProjectId AND am.PeriodKey = ti.PeriodKey
  JOIN cfg.TableDef              AS td  ON td.Id = ti.TableDefId
  JOIN cfg.SheetDef              AS sd  ON sd.Id = td.SheetDefId
  LEFT JOIN doc.DocumentSheet    AS dsh ON dsh.Id = ti.SheetCopyId
  LEFT JOIN doc.TableRow         AS r   ON r.PeriodKey = g.PeriodKey AND r.TableInstanceId = g.TableInstanceId
                                       AND r.RowKey = g.RowKey AND r.IsDeleted = 0
 WHERE NOT (g.RunDocumentId IS NULL
            AND EXISTS (SELECT 1 FROM calc.CalculationRun AS own
                         WHERE own.Status = N'Current' AND own.DocumentId = g.DocumentId AND own.PeriodKey = g.PeriodKey))
  -- R4: not the rows hidden in an approved month, as in rpt.v_CalculationResult.
  AND NOT EXISTS (SELECT 1 FROM rpt.fn_HiddenRows() AS h
                   WHERE h.PeriodKey = g.PeriodKey AND h.TableInstanceId = g.TableInstanceId AND h.RowKey = g.RowKey)
  AND ISNULL(am.PeriodKey, 0) <> ti.PeriodKey
UNION ALL
SELECT d.ProjectId, pr.Code AS ProjectCode, g.DocumentId, d.BusinessKey AS DocumentKey, g.PeriodKey,
       g.PeriodKey / 100 AS [Year], CAST(g.PeriodKey % 100 AS tinyint) AS [Month],
       sd.Code AS SheetCode, td.Code AS TableCode, ti.SheetCopyId, CAST(COALESCE(dsh.CopyOrdinal, 1) AS smallint) AS SheetCopyOrdinal, g.TableInstanceId, g.RowKey, r.Id AS RowId,
       CASE WHEN g.Counted = g.Total THEN N'Calculated'
            WHEN g.Counted > 0 THEN N'Partly'
            WHEN g.Inactive = 0 THEN N'Not calculated — empty status'
            ELSE N'Not calculated — inactive' END AS CalculationStatus,
       STUFF((SELECT N', ' + m.Code
                FROM calc.CalculationRowStatus AS x
                JOIN calc.Methodology AS m ON m.Id = x.MethodologyId
               WHERE x.CalculationRunId = g.CalculationRunId AND x.TableInstanceId = g.TableInstanceId
                 AND x.RowKey = g.RowKey AND x.Reason = 0
               ORDER BY m.Code
                 FOR XML PATH('')), 1, 2, N'') AS CountedBy,
       STUFF((SELECT N', ' + m.Code + CASE x.Reason WHEN 2 THEN N' (empty status)' ELSE N' (inactive)' END
                FROM calc.CalculationRowStatus AS x
                JOIN calc.Methodology AS m ON m.Id = x.MethodologyId
               WHERE x.CalculationRunId = g.CalculationRunId AND x.TableInstanceId = g.TableInstanceId
                 AND x.RowKey = g.RowKey AND x.Reason <> 0
               ORDER BY m.Code
                 FOR XML PATH('')), 1, 2, N'') AS NotCountedBy,
       g.CalculationRunId,
       CAST(1 AS bit) AS IsArchived
  -- F321: from the document by its tables to the runs, of the document or of the whole project, of the month or of the year, and only then to the states, by
  -- the first two columns of their key. Grouped first and joined afterwards, the states of all projects were read for one. A run belongs to the project
  -- of its documents (CK_CalculationRun_Owner). TOP, all there are: it keeps the server from making a join of the grouping again.
  FROM doc.Document              AS d
  JOIN doc.Project               AS pr  ON pr.Id = d.ProjectId
  JOIN arc.TableInstance         AS ti  ON ti.DocumentId = d.Id
  JOIN arc.v_CalcRunEff AS run ON run.ProjectId = pr.Id AND run.Status = N'Current'
                                      AND (run.PeriodKey = ti.PeriodKey OR run.PeriodKey IS NULL) AND (run.DocumentId = d.Id OR run.DocumentId IS NULL)
 CROSS APPLY (SELECT TOP (9223372036854775807) run.Id AS CalculationRunId, run.DocumentId AS RunDocumentId, d.Id AS DocumentId, ti.PeriodKey, ti.Id AS TableInstanceId, s.RowKey,
                     COUNT(*) AS Total,
                     SUM(CASE WHEN s.Reason = 0 THEN 1 ELSE 0 END) AS Counted,
                     SUM(CASE WHEN s.Reason = 1 THEN 1 ELSE 0 END) AS Inactive
                FROM calc.CalculationRowStatus AS s
               WHERE s.CalculationRunId = run.Id AND s.TableInstanceId = ti.Id AND s.PeriodKey = ti.PeriodKey
               GROUP BY s.RowKey) AS g
  LEFT JOIN rpt.fn_ArchivedMonths() AS am ON am.ProjectId = d.ProjectId AND am.PeriodKey = ti.PeriodKey
  JOIN cfg.TableDef              AS td  ON td.Id = ti.TableDefId
  JOIN cfg.SheetDef              AS sd  ON sd.Id = td.SheetDefId
  LEFT JOIN doc.DocumentSheet    AS dsh ON dsh.Id = ti.SheetCopyId
  LEFT JOIN arc.TableRow         AS r   ON r.PeriodKey = g.PeriodKey AND r.TableInstanceId = g.TableInstanceId
                                       AND r.RowKey = g.RowKey AND r.IsDeleted = 0
 WHERE NOT (g.RunDocumentId IS NULL
            AND EXISTS (SELECT 1 FROM arc.v_CalcRunEff AS own
                         WHERE own.Status = N'Current' AND own.DocumentId = g.DocumentId AND own.PeriodKey = g.PeriodKey))
  -- R4: not the rows hidden in an approved month, as in rpt.v_CalculationResult.
  AND NOT EXISTS (SELECT 1 FROM rpt.fn_HiddenRows() AS h
                   WHERE h.PeriodKey = g.PeriodKey AND h.TableInstanceId = g.TableInstanceId AND h.RowKey = g.RowKey)
  AND am.PeriodKey = ti.PeriodKey;
GO

-- ⛔ Право читання для ОБЛІКОВОГО ЗАПИСУ SSRS — роль бази `rpt_reader`:
-- SELECT на всю схему `rpt` і нічого більше. Вʼюхи й таблиці `doc`/`cfg`/`wf`/
-- `uom` належать тому самому власнику (dbo), тож ланцюг власності не
-- рветься і прямого доступу до них роль не отримує. Нові вʼюхи генератора
-- право отримують автоматично — воно на схему, а не на об'єкт.
-- DBA додає до ролі обліковий запис джерела даних SSRS:
--     ALTER ROLE rpt_reader ADD MEMBER [DOMAIN\svc-ssrs];
IF DATABASE_PRINCIPAL_ID(N'rpt_reader') IS NULL
    CREATE ROLE rpt_reader;
GRANT SELECT ON SCHEMA::rpt TO rpt_reader;
GO

-- AN-10 (D-265, НФ-8.5): роль бази `ecr_viewer` — «бачить УСЕ» для довіреного
-- акаунта (DBA, діагностика). НЕ плутати з `rpt_reader` (SSRS, лише `rpt`).
-- Права: членство у `db_datareader` (SELECT на ВСІ схеми бази, зокрема майбутні)
-- + VIEW DEFINITION. Жодних ALTER/CREATE/INSERT/UPDATE/DELETE/EXECUTE.
-- Роль створюється ПОРОЖНЬОЮ; членство видає deploy-ecr.ps1 / setup-dev-db.ps1
-- параметром -ViewerAccount (або DBA вручну: ALTER ROLE ecr_viewer ADD MEMBER ...).
-- ⛔ Акаунт служби EcrApi/EcrWorker членом НЕ робити: це довірений ЧИТАЧ, а не
-- виконавець; службі потрібні власні права запису.
IF DATABASE_PRINCIPAL_ID(N'ecr_viewer') IS NULL
    CREATE ROLE ecr_viewer;
IF IS_ROLEMEMBER(N'db_datareader', N'ecr_viewer') = 0
    ALTER ROLE db_datareader ADD MEMBER ecr_viewer;
GRANT VIEW DEFINITION TO ecr_viewer;
GO
-- ⛔ Секрети — НЕ «дані звітності»: DENY має пріоритет над db_datareader.
-- Хеші паролів і штамп сесії користувачів, ключі кільця Data Protection (XML).
IF OBJECT_ID(N'sec.DataProtectionKey', N'U') IS NOT NULL
    DENY SELECT ON OBJECT::sec.DataProtectionKey TO ecr_viewer;
IF OBJECT_ID(N'sec.[User]', N'U') IS NOT NULL
    DENY SELECT ON OBJECT::sec.[User] (PasswordHash, SecurityStamp) TO ecr_viewer;
GO

-- F170: the kinds of the columns of published versions that have none yet (a database that is updated), and the function that worked them out before.
EXEC rpt.usp_KeepColumnKinds;
GO
IF OBJECT_ID(N'rpt.fn_MonthSumColumns', N'IF') IS NOT NULL
    DROP FUNCTION rpt.fn_MonthSumColumns;
GO
