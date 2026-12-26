-- GOLDEN: rpt.usp_GenerateTemplateViews from origin/main 1b6a4a22f (per-column loop, before the set-based rewrite),
-- unchanged except the name and the change of the view texts since (R4: bindings of an approved sheet month; an empty owner month stays empty). Reference for ReportViewGenerationWorkTests (AC-4): the set-based procedure must give byte-identical views.
CREATE OR ALTER PROCEDURE rpt.usp_GenerateTemplateViews_GoldenMain1221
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

    -- PSS-10: межа очікування Sch-M на DDL однієї вʼюхи і кількість спроб.
    DECLARE @entryTran int = @@TRANCOUNT, @ddlWait int = COALESCE(@DdlLockTimeoutMs, 5000), @ddlTries int = COALESCE(@DdlMaxAttempts, 3);
    DECLARE @ddlBudget int = COALESCE(@DdlTotalBudgetMs, 30000), @ddlSpent int = 0, @ddlStart datetime2(3);
    IF @ddlWait < 1 OR @ddlTries < 1 OR @ddlBudget < 1
        THROW 50017, N'rpt.usp_GenerateTemplateViews: @DdlLockTimeoutMs, @DdlMaxAttempts і @DdlTotalBudgetMs мають бути додатними.', 1;
    DECLARE @ddlWrap nvarchar(200) = N'SET LOCK_TIMEOUT ' + CAST(@ddlWait AS nvarchar(10)) + N'; EXEC sys.sp_executesql @d;';
    DECLARE @ddlAttempt int, @blocked int = 0, @blockedWho nvarchar(2000);

    -- Відбиток входів рахується ДО генерації: зміна шаблону посеред неї не загубиться (наступний старт побачить різницю).
    DECLARE @fp varchar(64) = rpt.fn_ViewsFingerprint(@MonthRouting);
    DECLARE @fpName sysname = N'ecr.views.fingerprint';

    DECLARE @result TABLE (TableDefId int NOT NULL, ViewName sysname NOT NULL, Action nvarchar(16) NOT NULL);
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
    DELETE FROM @tables
     WHERE ViewName IN (SELECT t2.ViewName FROM @tables AS t2 GROUP BY t2.ViewName HAVING COUNT(*) > 1);

    DELETE FROM @tables WHERE @TemplateVersionId IS NOT NULL AND TemplateVersionId <> @TemplateVersionId;

    -- AN-155d: пропуск, якщо входи не змінилися з останньої успішної повної генерації й усі вʼюхи на місці.
    IF @OnlyIfChanged = 1 AND @TemplateVersionId IS NULL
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
        SELECT CAST(0 AS int) AS TableDefId, CAST(N'' AS nvarchar(400)) AS ViewName, CAST(N'Skipped' AS nvarchar(16)) AS Action;
        RETURN;
    END

    DECLARE @sheet int, @header nvarchar(400), @view sysname;
    DECLARE @select nvarchar(max), @selectText nvarchar(max), @joins nvarchar(max), @sql nvarchar(max), @existing nvarchar(max), @message nvarchar(2048);
    DECLARE @colId int, @colCode nvarchar(64), @colType tinyint, @alias nvarchar(16), @n int;
    -- Q-17.7: власність значень MonthsInColumns (місячний стовпець M{m} — в екземплярі періоду m,
    -- введений не-місячний — в екземплярі-якорі року). @monthMask: біт m — потрібен власник-місяць m.
    DECLARE @limCols int, @limText int;   -- B6 L8 / B170: бюджет 1024 колонок
    DECLARE @layout tinyint, @isMonth bit, @monthNo tinyint, @isInput bit, @monthMask int, @needAnchor bit,
            @ownerRows nvarchar(max), @ownerCells nvarchar(max), @valueCol nvarchar(256), @extra int, @mi int;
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
    DECLARE @held nvarchar(max), @stateJoin nvarchar(max), @ownerState nvarchar(max);   -- R4: the bindings of an approved sheet month
    DECLARE @rvPack nvarchar(max), @rvChoose nvarchar(max), @rvExprs nvarchar(max), @rvPred bit, @rvDer nvarchar(max), @rvOwn nvarchar(max), @rvGen nvarchar(max),
            @plainAgg nvarchar(max), @plainCnt int, @numRef nvarchar(max), @strRef nvarchar(max),
            @famAgg nvarchar(max), @pkExpr nvarchar(16), @rvRef nvarchar(8), @fromSql nvarchar(max), @tiAp nvarchar(max), @rowApply nvarchar(max);
    -- RS (копії аркушів): службові колонки _SheetCopyOrdinal/_SheetDisplayName — у КІНЦІ списку (адитивні, як <Код>_Text).
    DECLARE @sheetNameLit nvarchar(max), @copyCols nvarchar(max), @sheetGroupJoin nvarchar(max);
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
    -- ✎ LAND-YEAR L5 (D-NEW): обчислювані колонки (Formula 6, Calculated 8) версії з Layout = 1 (YearWithMonthColumns) мають
    -- того самого власника, що й введені (MonthColumnRouter.OwnerOf з RoutesComputedVersion): місячна C_Mm - екземпляр періоду m,
    -- не-місячна - якір року; власна копія рядка перегляду ЗАТІНЕНА повністю (MonthRoutedCellStore), Calculated - число
    -- актуального прогону періоду-власника (CalculatedCellOverlay L2b). Спадковий прапор @MonthRouting сам обчислюваних
    -- НЕ маршрутизує - лише @rc (розкладка версії). Копії аркушів і не-місячні проєкти - власна копія, як і в API.
    -- @rc - версія вʼюхи з Layout = 1; @rcCol - поточна колонка маршрутизована обчислювана; @rcSlots - їхні слоти (поза sc);
    -- @owner - умова «рядок читає власника» (місячний проєкт, оригінал аркуша); @orv* - числа прогонів власників (L5b).
    DECLARE @rc bit, @rcCol bit, @rcSlots nvarchar(max), @owner nvarchar(200), @orvIds nvarchar(max), @orvSlots nvarchar(max),
            @orvPack nvarchar(max), @orvExprs nvarchar(max), @orvStub nvarchar(max), @orvStubRv nvarchar(max), @orvText nvarchar(max), @orvOn bit;
    SET @owner = N'p.PeriodKind = 0 AND ti.SheetCopyId IS NULL';
    -- ✎ PERF (B-rpt 23.11): фрагменти тексту колонки - рядком на колонку (Seq = @n), склеюються ОДИН раз після циклу (FOR XML PATH,
    -- D-101): дописування до nvarchar(max) у циклі копіювало весь рядок щоразу (квадратично). Порядок і байти тексту ті самі.
    DECLARE @acc TABLE (Seq int NOT NULL PRIMARY KEY, Sel nvarchar(max) NOT NULL, SelText nvarchar(max) NOT NULL, SelRv nvarchar(max) NOT NULL,
                        SelTextRv nvarchar(max) NOT NULL, Joins nvarchar(max) NOT NULL, PlainAgg nvarchar(max) NOT NULL, PlainAggS nvarchar(max) NOT NULL,
                        ScAggS nvarchar(max) NOT NULL, FamAgg nvarchar(max) NOT NULL, RvIds nvarchar(max) NOT NULL, RvAgg nvarchar(max) NOT NULL,
                        RvPack nvarchar(max) NOT NULL, RvExprs nvarchar(max) NOT NULL, OrvIds nvarchar(max) NOT NULL, OrvSlots nvarchar(max) NOT NULL,
                        OrvPack nvarchar(max) NOT NULL, OrvExprs nvarchar(max) NOT NULL, OrvStub nvarchar(max) NOT NULL, OrvStubRv nvarchar(max) NOT NULL,
                        RcSlots nvarchar(max) NOT NULL);

    DECLARE cur_views CURSOR LOCAL FAST_FORWARD FOR
        SELECT TableDefId, SheetDefId, Header, ViewName FROM @tables ORDER BY TableDefId;
    OPEN cur_views;
    FETCH NEXT FROM cur_views INTO @id, @sheet, @header, @view;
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
        SET @layout = (SELECT LayoutKind FROM cfg.TableDef WHERE Id = @id);
        -- D-474: маршрутизація місяців ДЛЯ ЦІЄЇ ВЕРСІЇ - прапор (усі версії) або розкладка версії YearWithMonthColumns (1).
        -- Прапор ON або Layout = 0 - текст вʼюхи рівно той самий, що до D-474.
        SET @mr = CASE WHEN @MonthRouting = 1
                         OR EXISTS (SELECT 1 FROM cfg.SheetDef AS lsd JOIN cfg.TemplateVersion AS ltv ON ltv.Id = lsd.TemplateVersionId
                                     WHERE lsd.Id = @sheet AND ltv.Layout = 1) THEN 1 ELSE 0 END;
        -- ✎ L5: обчислювані маршрутизуються лише за розкладкою версії (та сама умова, без прапора).
        SET @rc = CASE WHEN EXISTS (SELECT 1 FROM cfg.SheetDef AS lsd JOIN cfg.TemplateVersion AS ltv ON ltv.Id = lsd.TemplateVersionId
                                     WHERE lsd.Id = @sheet AND ltv.Layout = 1) THEN 1 ELSE 0 END;
        SELECT @rcSlots = N'', @orvIds = N'', @orvSlots = N'', @orvPack = N'', @orvExprs = N'', @orvStub = N'', @orvStubRv = N'', @orvText = N'', @orvOn = 0;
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
                               AND (a.SheetCopyId = ti.SheetCopyId OR (a.SheetCopyId IS NULL AND ti.SheetCopyId IS NULL))');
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
            GOTO next_table;
        END
        SET @colId = (SELECT MIN(Id) FROM cfg.ColumnDef WHERE TableDefId = @id AND IsDeleted = 0);
        WHILE @colId IS NOT NULL
        BEGIN
            SELECT @colCode = Code, @colType = DataType, @isMonth = IsMonthColumn, @monthNo = MonthNumber
              FROM cfg.ColumnDef WHERE Id = @colId;
            SET @n = @n + 1;
            -- ✎ PERF: фрагменти ЦІЄЇ колонки (рядок @acc наприкінці ітерації); значення таблиці склеюються після циклу.
            SELECT @select = N'', @selectText = N'', @selectRv = N'', @selectTextRv = N'', @joins = N'', @plainAgg = N'', @plainAggS = N'',
                   @scAggS = N'', @famAgg = N'', @rvIds = N'', @rvAgg = N'', @rvPack = N'', @rvExprs = N'', @orvIds = N'', @orvSlots = N'',
                   @orvPack = N'', @orvExprs = N'', @orvStub = N'', @orvStubRv = N'', @rcSlots = N'';
            SET @alias = N'c' + CAST(@n AS nvarchar(10));
            SET @valueCol = @alias + N'.'
                + CASE @colType
                      WHEN 0 THEN N'ValueString'
                      WHEN 3 THEN N'ValueBool'
                      WHEN 4 THEN N'ValueDate'
                      WHEN 5 THEN N'ValueRegistryEntryId'
                      WHEN 7 THEN N'ValueUnitId'
                      ELSE N'ValueNumeric'
                  END;
            -- Q-17.7: MonthsInColumns — ВВЕДЕНИЙ стовпець (не Formula/Calculated) читається з комірки власника;
            -- власна копія в рядку перегляду лишається запасним значенням (до консолідації даних і після неї
            -- до -PurgeCopies). Похідні (Formula/Calculated) і всі інші розкладки — як було.
            -- ✎ L5: обчислювана колонка версії з Layout = 1 (@rc) маршрутизується так само (власник - той самий).
            SET @routed = CASE WHEN @mr = 1 AND @layout = 0 AND (@colType NOT IN (6, 8) OR (@rc = 1 AND @colType IN (6, 8)))
                                    AND (@isMonth = 0 OR @monthNo BETWEEN 1 AND 12) THEN 1 ELSE 0 END;
            SET @rcCol = CASE WHEN @routed = 1 AND @colType IN (6, 8) THEN 1 ELSE 0 END;

            SET @numRef = @alias + N'.ValueNumeric';
            SET @strRef = @alias + N'.ValueString';
            IF @routed = 0
            BEGIN
                -- Q-17.perf (T3_00 Land: 232 колонки = 232 LEFT JOIN doc.CellValue = 233 seek-ів на рядок, 5,4 млн виконань):
                -- усі НЕмаршрутизовані колонки (PerPeriodInstance/Static, а в MonthsInColumns - Formula/Calculated) читає ОДИН
                -- apply pc по ключу рядка (PeriodKey, TableRowId) з умовною агрегацією; ключ комірки унікальний, тож MAX = саме значення.
                -- ✎ F-9: і без прапора теж (раніше - LEFT JOIN doc.CellValue c<n> на колонку; компіляція 15-150+ с).
                SET @raw1 = SUBSTRING(@valueCol, LEN(@alias) + 2, 64);
                SET @plainAgg = @plainAgg + N', '
                    + CASE WHEN @colType = 3
                           THEN N'MAX(CAST(CASE WHEN x.ColumnDefId = ' + CAST(@colId AS nvarchar(10)) + N' THEN x.' + @raw1 + N' END AS tinyint))'
                           ELSE N'MAX(CASE WHEN x.ColumnDefId = ' + CAST(@colId AS nvarchar(10)) + N' THEN x.' + @raw1 + N' END)' END
                    + N' AS v' + CAST(@n AS nvarchar(10));
                SET @numRef = N'pc.v' + CAST(@n AS nvarchar(10));
                SET @strRef = N'pc.s' + CAST(@n AS nvarchar(10));
                IF @colType IN (6, 8)
                    SET @plainAgg = @plainAgg + N', MAX(CASE WHEN x.ColumnDefId = ' + CAST(@colId AS nvarchar(10)) + N' THEN x.ValueString END) AS s'
                                  + CAST(@n AS nvarchar(10));
                -- Q-17.slotmap: той самий агрегат за слотом (m.Slot) - для вʼюхи з маршрутизованими колонками (вибір нижче).
                SET @plainAggS = @plainAggS + N', '
                    + CASE WHEN @colType = 3
                           THEN N'MAX(CAST(CASE WHEN m.Slot = ' + CAST(@n AS nvarchar(10)) + N' THEN x.' + @raw1 + N' END AS tinyint))'
                           ELSE N'MAX(CASE WHEN m.Slot = ' + CAST(@n AS nvarchar(10)) + N' THEN x.' + @raw1 + N' END)' END
                    + N' AS v' + CAST(@n AS nvarchar(10))
                    + CASE WHEN @colType IN (6, 8)
                           THEN N', MAX(CASE WHEN m.Slot = ' + CAST(@n AS nvarchar(10)) + N' THEN x.ValueString END) AS s' + CAST(@n AS nvarchar(10))
                           ELSE N'' END;
                INSERT INTO @slot (ColumnDefId, Slot, Mo) VALUES (@colId, @n, NULL);
                SET @plainCnt = @plainCnt + 1;
                SET @valueCol = CASE WHEN @colType = 3 THEN N'CAST(pc.v' + CAST(@n AS nvarchar(10)) + N' AS bit)'
                                     ELSE N'pc.v' + CAST(@n AS nvarchar(10)) END;
            END
            ELSE
            BEGIN
                -- ⛔ Q-17.fix (B1): жодного приєднання doc.CellValue НА КОЛОНКУ - ліміт SQL Server 256 таблиць у запиті
                -- (T9_04 Land: 203 колонки давали 399 таблиць). Значення введених колонок читає ОДИН OUTER APPLY на
                -- кожного власника (власна копія; кожен із ≤ 12 місяців; якір): умовна агрегація MAX(CASE ColumnDefId)
                -- по ключу комірки (PeriodKey, TableRowId, ColumnDefId) унікальна, тож MAX = саме це значення.
                -- Тип значення той самий: bit читається як tinyint і повертається CAST(.. AS bit).
                SET @raw1 = SUBSTRING(@valueCol, LEN(@alias) + 2, 64);   -- ValueNumeric / ValueString / ...
                SET @aggBody = CASE WHEN @colType = 3
                                THEN N'MAX(CAST(CASE WHEN x.ColumnDefId = ' + CAST(@colId AS nvarchar(10)) + N' THEN x.' + @raw1 + N' END AS tinyint))'
                                ELSE N'MAX(CASE WHEN x.ColumnDefId = ' + CAST(@colId AS nvarchar(10)) + N' THEN x.' + @raw1 + N' END)'
                           END;
                SET @agg = @aggBody + N' AS v' + CAST(@n AS nvarchar(10));
                -- Власник місячної колонки - екземпляр її місяця: ОКРЕМИЙ apply на кожен місяць-власник (P2-1, OwnerNo 100 + m),
                -- що читає лише екземпляр цього місяця й лише колонки цього місяця (seek по ключах). Один спільний apply
                -- на всі місяці давав ~12·C² операцій на рядок (340x повільніше за OFF на T9_04 Land), а окремі apply
                -- оптимізатор викидає, коли колонки їхнього місяця не вибрані.
                SET @mi = CASE WHEN @isMonth = 1 THEN 100 + @monthNo ELSE 0 END;
                IF @isMonth = 1
                    SET @monthMask = 1;
                ELSE
                    SET @needAnchor = 1;

                -- P2-1 (Audit-2 проход C, p61 -> viewfix): обчислена комірка (IsCalculated = 1) екземпляра перегляду, що НЕСЕ
                -- значення, - СВОЯ і приховує значення власника (так її віддає зріз API: MonthRoutedCellStore лишає обчислені,
                -- шаруючи власника лише над введеними). Порожня обчислена (IsEmpty, результат NULL) значення власника НЕ
                -- приховує. Правило - на рівні КОМІРКИ: значення = COALESCE(власна обчислена, власник, власна копія).
                -- Власна обчислена читається ОКРЕМИМ apply sc (OwnerNo -2) лише по обчислених комірках рядка (їх мало, а то й нема),
                -- а не другим агрегатом на колонку в sv: p61 (прапор k<n> у sv) подвоював роботу sv (T10_03 / T11_03 у 2-4 рази).
                -- Q-17.perf3 (Land T9_04 ON 2,2-2,4 с проти OFF 0,5-0,8 с): власна копія - у СПІЛЬНОМУ apply pc (ті самі рядки й той
                -- самий агрегат), а не окремим apply sv (зайвий seek і прохід на рядок, +~200 агрегатів у тексті й компіляції).
                SET @plainAgg = @plainAgg + N', ' + @agg
                    + CASE WHEN @rcCol = 1 THEN N', MAX(CASE WHEN x.ColumnDefId = ' + CAST(@colId AS nvarchar(10)) + N' THEN x.ValueString END) AS s'
                                                + CAST(@n AS nvarchar(10)) ELSE N'' END;
                SET @plainCnt = @plainCnt + 1;
                -- Q-17.slotmap: pc і sc - за слотом (рядок мапи з Mo: місяць колонки або 0 = якір року).
                -- ✎ L5: маршрутизована обчислювана - ще й рядковий результат s<n> (супутник _Text власної копії).
                SET @plainAggS = @plainAggS + N', ' + CASE WHEN @colType = 3
                    THEN N'MAX(CAST(CASE WHEN m.Slot = ' + CAST(@n AS nvarchar(10)) + N' THEN x.' + @raw1 + N' END AS tinyint))'
                    ELSE N'MAX(CASE WHEN m.Slot = ' + CAST(@n AS nvarchar(10)) + N' THEN x.' + @raw1 + N' END)' END
                    + N' AS v' + CAST(@n AS nvarchar(10))
                    + CASE WHEN @rcCol = 1 THEN N', MAX(CASE WHEN m.Slot = ' + CAST(@n AS nvarchar(10)) + N' THEN x.ValueString END) AS s'
                                                + CAST(@n AS nvarchar(10)) ELSE N'' END;
                -- ✎ L5: у маршрутизованій обчислюваній колонці кожна комірка - обчислена (IsCalculated = 1), а власна копія затінена
                -- (API): шару sc у неї немає - її слот не йде в sc ані агрегатом, ані скануванням (Land T9_04: ~3 448 обчислених
                -- комірок екземпляра).
                IF @rcCol = 1
                    SET @rcSlots = @rcSlots + N',' + CAST(@n AS nvarchar(10));
                -- area-f-owner-month-once: in a year layout an entered column has none either, see below.
                ELSE IF @rc = 0
                    SET @scAggS = @scAggS + N', ' + CASE WHEN @colType = 3
                        THEN N'MAX(CAST(CASE WHEN m.Slot = ' + CAST(@n AS nvarchar(10)) + N' THEN x.' + @raw1 + N' END AS tinyint))'
                        ELSE N'MAX(CASE WHEN m.Slot = ' + CAST(@n AS nvarchar(10)) + N' THEN x.' + @raw1 + N' END)' END
                        + N' AS cv' + CAST(@n AS nvarchar(10));
                INSERT INTO @slot (ColumnDefId, Slot, Mo) VALUES (@colId, @n, CASE WHEN @isMonth = 1 THEN @monthNo ELSE 0 END);
                -- Q-17.perf3: fam агрегував УСІ комірки 12 екземплярів року (45 520 рядків на T9_04 Land, 1,96 с CPU з 3,0) через
                -- ~200 CASE (ColumnDefId + місяць/якір) на кожну. Тепер у агрегацію йдуть лише комірки, що НАЛЕЖАТЬ власнику (мапа fm
                -- (ColumnDefId, Mo, n): Mo - місяць колонки або 0 = якір року; хеш-зʼєднання), а колонку вибирає номер слота fm.n.
                -- Значення ті самі: решта комірок у старому тексті давала NULL у кожен агрегат; MAX нечутливий до дублікатів.
                SET @famAgg = @famAgg + N', ' + CASE WHEN @colType = 3
                    THEN N'MAX(CAST(CASE WHEN fm.Slot = ' + CAST(@n AS nvarchar(10)) + N' THEN c.' + @raw1 + N' END AS tinyint))'
                    ELSE N'MAX(CASE WHEN fm.Slot = ' + CAST(@n AS nvarchar(10)) + N' THEN c.' + @raw1 + N' END)' END
                    + N' AS v' + CAST(@n AS nvarchar(10))
                    + CASE WHEN @rcCol = 1 THEN N', MAX(CASE WHEN fm.Slot = ' + CAST(@n AS nvarchar(10)) + N' THEN c.ValueString END) AS s'
                                                + CAST(@n AS nvarchar(10)) ELSE N'' END;

                IF @rcCol = 1
                BEGIN
                    -- ✎ L5: обчислювана - значення ВЛАСНИКА без запасної власної копії (вона затінена, як у MonthRoutedCellStore:
                    -- немає комірки власника - NULL); не-місячний проєкт і копія аркуша - власна копія (API їх не маршрутизує).
                    -- Супутник _Text - з того самого джерела (s<n> власника або власної копії).
                    SET @valueCol = N'CASE WHEN ' + @owner + N' THEN fam.v' + CAST(@n AS nvarchar(10)) + N' ELSE pc.v' + CAST(@n AS nvarchar(10)) + N' END';
                    SET @numRef = @valueCol;
                    SET @strRef = N'CASE WHEN ' + @owner + N' THEN fam.s' + CAST(@n AS nvarchar(10)) + N' ELSE pc.s' + CAST(@n AS nvarchar(10)) + N' END';
                END
                ELSE
                BEGIN
                    SET @valueCol = N'COALESCE(sc.cv' + CAST(@n AS nvarchar(10)) + N', '
                                  + N'fam.v' + CAST(@n AS nvarchar(10)) + N', pc.v' + CAST(@n AS nvarchar(10)) + N')';
                    -- fx-one-cell-two-numbers, changed on purpose 12.2026, here in the old per-column form: in a year layout an entered column shows the
                    -- number of the month that owns it; a copy of the sheet is never the owner ("OR @rc = 1" at SheetCopyId below).
                    -- area-f-owner-month-once, changed on purpose 12.2026: if the owner is empty the column is empty. Before, an old number that lay in the
                    -- opened month came back, and a sum over the year counted a number which no page shows.
                    IF @rc = 1
                        SET @valueCol = N'CASE WHEN ' + @owner + N' THEN fam.v' + CAST(@n AS nvarchar(10)) + N' ELSE pc.v'
                                      + CAST(@n AS nvarchar(10)) + N' END';
                    IF @colType = 3
                        SET @valueCol = N'CAST(' + @valueCol + N' AS bit)';
                END
            END

            -- Q-17.recalc: колонка Calculated (8) у зрізі API - число методології (CalculatedCellOverlay, calc.CalculationResult),
            -- а не doc.CellValue. Вʼюха бере його з OUTER APPLY rv (нижче), а матеріалізоване значення лишає запасним.
            SET @valueColRv = @valueCol;
            IF @colType = 8
            BEGIN
                SET @valueColRv = N'COALESCE(' + @rvRef + N'.rv' + CAST(@n AS nvarchar(10)) + N', ' + @valueCol + N')';
                SET @rvIds = @rvIds + N', ' + CAST(@colId AS nvarchar(10));
                -- Переможець - прив'язка з найбільшим Id: рядок "Id (10 цифр) + значення або N" береться через MAX і розпаковується.
                SET @rvAgg = @rvAgg + N', CAST(NULLIF(SUBSTRING(MAX(CASE WHEN q.ColumnDefId = ' + CAST(@colId AS nvarchar(10))
                           + N' THEN q.Pack END), 11, 60), ''N'') AS decimal(34, 16)) AS rv' + CAST(@n AS nvarchar(10));
                -- Q-17.perf: наборовий варіант - пакет колонки з похідних ro (результат екземпляра цього рядка) і rg (загальний);
                -- «власний > загальний» ПО ПРИВ'ЯЗЦІ: переможець - найбільший Id прив'язки серед обох, при рівному - власний.
                SET @rvPack = @rvPack + N', MAX(CASE WHEN q.ColumnDefId = ' + CAST(@colId AS nvarchar(10)) + N' THEN q.Pack END) AS p' + CAST(@n AS nvarchar(10));
                -- Пакет - двійковий (4 Б Id прив'язки + 1 Б «є число» + 20 Б decimal(34,16)): рядки хеш-таблиці не мають перевищити 8060 Б
                -- (nvarchar-пакет x 40 колонок Calculated давав "worktable ... exceeds 8060").
                SET @rvExprs = @rvExprs + N', CASE WHEN SUBSTRING(rvx.p' + CAST(@n AS nvarchar(10)) + N', 5, 1) = 0x01 THEN CAST(SUBSTRING(rvx.p'
                             + CAST(@n AS nvarchar(10)) + N', 6, 20) AS decimal(34, 16)) END AS rv' + CAST(@n AS nvarchar(10));
                -- ✎ L5b: маршрутизована Calculated (рік) - число АКТУАЛЬНОГО ПРОГОНУ ПЕРІОДУ-ВЛАСНИКА (orv нижче, CalculatedCellOverlay L2b:
                -- місячна m - прогін періоду m, не-місячна - якоря; «свій» екземпляр - оригінал таблиці у власнику), запасне - матеріалізоване
                -- значення власника. Рядки без маршрутизації (не-місячний проєкт, копія аркуша) - як і раніше: прогін свого періоду (rv)
                -- і власна копія. Предикатна прив'язка (@rvPred = 1): orv не рахується - число періоду перегляду (rv), запасне -
                -- матеріалізоване значення власника (D-NEW, відкрите питання в листі готовності).
                IF @rcCol = 1
                BEGIN
                    SET @valueColRv = N'CASE WHEN ' + @owner + N' THEN COALESCE(orv.rv' + CAST(@n AS nvarchar(10)) + N', fam.v' + CAST(@n AS nvarchar(10))
                                    + N') ELSE COALESCE(' + @rvRef + N'.rv' + CAST(@n AS nvarchar(10)) + N', pc.v' + CAST(@n AS nvarchar(10)) + N') END';
                    SET @orvIds = @orvIds + N', ' + CAST(@colId AS nvarchar(10));
                    SET @orvSlots = @orvSlots + N',' + CAST(@n AS nvarchar(10));
                    SET @orvPack = @orvPack + N', MAX(CASE WHEN q.Slot = ' + CAST(@n AS nvarchar(10)) + N' THEN q.Pack END) AS p' + CAST(@n AS nvarchar(10));
                    SET @orvExprs = @orvExprs + N', CASE WHEN SUBSTRING(k.p' + CAST(@n AS nvarchar(10)) + N', 5, 1) = 0x01 THEN CAST(SUBSTRING(k.p'
                                  + CAST(@n AS nvarchar(10)) + N', 6, 20) AS decimal(34, 16)) END AS rv' + CAST(@n AS nvarchar(10));
                    SET @orvStub = @orvStub + N', CAST(NULL AS decimal(34, 16)) AS rv' + CAST(@n AS nvarchar(10));
                    SET @orvStubRv = @orvStubRv + N', rv.rv' + CAST(@n AS nvarchar(10)) + N' AS rv' + CAST(@n AS nvarchar(10));
                END
            END

            SET @select = @select + N',
       ' + @valueCol + N' AS ' + QUOTENAME(@colCode);
            -- AN-147: колонка-супутник `<Код>_Text` лише для Formula/Calculated - РЯДКОВИЙ результат обчислення (ValueString);
            -- числова колонка вище не змінюється. Формула/Calculated маршрутизується лише у версії з Layout = 1 (✎ L5: тоді
            -- @numRef/@strRef - вирази власника вище); інакше (@routed = 0) і в режимі @MonthRouting = 1 супутник читає ту саму
            -- власну комірку (c<n> / pc). Супутники
            -- ідуть У КІНЦІ списку колонок (позиції наявних колонок не зсуваються). Колізія імені: якщо в таблиці вже є
            -- колонка з кодом `<Код>_Text`, супутник для цієї колонки ПРОПУСКАЄТЬСЯ (наявна колонка не підміняється).
            IF @colType IN (6, 8) AND NOT (@rc = 1 AND @isMonth = 1)   -- B170 / D-547: річна розкладка - місячні без _Text
               AND NOT EXISTS (SELECT 1 FROM cfg.ColumnDef
                                WHERE TableDefId = @id AND IsDeleted = 0 AND Code = @colCode + N'_Text')
                SET @selectText = @selectText + N',
       CASE WHEN ' + @numRef + N' IS NULL THEN ' + @strRef + N' END AS '
                                + QUOTENAME(@colCode + N'_Text');
            -- Варіант з rv: для Calculated супутник заповнюється ЛИШЕ коли ПІДСУМКОВЕ число (результат методології, інакше
            -- матеріалізоване - те, що віддає числова колонка) порожнє; методологія дала число - супутник NULL.
            IF @colType IN (6, 8) AND NOT (@rc = 1 AND @isMonth = 1)   -- B170 / D-547: річна розкладка - місячні без _Text
               AND NOT EXISTS (SELECT 1 FROM cfg.ColumnDef
                                WHERE TableDefId = @id AND IsDeleted = 0 AND Code = @colCode + N'_Text')
                SET @selectTextRv = @selectTextRv + N',
       CASE WHEN ' + CASE WHEN @colType = 8 AND @rcCol = 1 THEN @valueColRv   -- ✎ L5b: підсумкове число власника
                          WHEN @colType = 8 THEN N'COALESCE(' + @rvRef + N'.rv' + CAST(@n AS nvarchar(10)) + N', ' + @numRef + N')'
                          ELSE @numRef END
                                + N' IS NULL THEN ' + @strRef + N' END AS '
                                + QUOTENAME(@colCode + N'_Text');
            SET @selectRv = @selectRv + N',
       ' + @valueColRv + N' AS ' + QUOTENAME(@colCode);
            INSERT INTO @acc (Seq, Sel, SelText, SelRv, SelTextRv, Joins, PlainAgg, PlainAggS, ScAggS, FamAgg, RvIds, RvAgg, RvPack, RvExprs,
                              OrvIds, OrvSlots, OrvPack, OrvExprs, OrvStub, OrvStubRv, RcSlots)
            VALUES (@n, @select, @selectText, @selectRv, @selectTextRv, @joins, @plainAgg, @plainAggS, @scAggS, @famAgg, @rvIds, @rvAgg,
                    @rvPack, @rvExprs, @orvIds, @orvSlots, @orvPack, @orvExprs, @orvStub, @orvStubRv, @rcSlots);
            SET @colId = (SELECT MIN(Id) FROM cfg.ColumnDef WHERE TableDefId = @id AND IsDeleted = 0 AND Id > @colId);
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
               @orvSlots = COALESCE((SELECT a.OrvSlots AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @orvPack = COALESCE((SELECT a.OrvPack AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @orvExprs = COALESCE((SELECT a.OrvExprs AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @orvStub = COALESCE((SELECT a.OrvStub AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @orvStubRv = COALESCE((SELECT a.OrvStubRv AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N''),
               @rcSlots = COALESCE((SELECT a.RcSlots AS [text()] FROM @acc AS a ORDER BY a.Seq FOR XML PATH(N''), TYPE).value(N'.', N'nvarchar(max)'), N'');
        SET @select = @select + @selectText;
        SET @selectRv = @selectRv + @selectTextRv;   -- AN-147: супутники й у варіанті з rv (Calculated числом методології)

        -- Q-17.7: приєднання власників — по одному екземпляру/рядку на потрібний місяць і на якір.
        -- Усі з'єднання — по ключах: UQ_TableInstance (PeriodKey, DocumentId, TableDefId) і UQ_TableRow_Key
        -- (PeriodKey, TableInstanceId, RowKey), обидва вирівняні по ps_ByPeriodKey; без підзапитів на рядок
        -- (якір — похідна таблиця по doc.Period, обчислюється один раз на запит). Лише Monthly-проєкти:
        -- у квартальних/річних ключ Year*100+Sequence означає не місяць.
        -- Q-17.slotmap: вʼюха з маршрутизованими колонками читає мапу слотів rpt.ViewSlot (pc, sc, fam); решта - як була.
        SET @useSlots = CASE WHEN @monthMask <> 0 OR @needAnchor = 1 THEN 1 ELSE 0 END;
        -- AN-163 (Land T3_00 1.0.14.0, Аудит-2 10.11: 7-19,6 с при бюджеті 5 с): pc/sc читають комірки рядка ЛИШЕ seek-ом по ОБОХ
        -- ключах (PeriodKey, TableRowId) кластерного індексу (id 1, ім'я не потрібне). Без підказки план, складений на іншому
        -- документі (параметри sp_executesql/SSRS), seek-ав лише PeriodKey і на КОЖЕН рядок перечитував усю партицію періоду:
        -- CellValue 588 виконань / 2,07 млн читань на 788 рядків (з підказкою - 788 / 3 688), CPU 55 с при DOP 12.
        IF @plainCnt > 0
        BEGIN
            SET @joins = @joins + CASE WHEN @useSlots = 1 THEN N'
OUTER APPLY (SELECT ' + STUFF(@plainAggS, 1, 2, N'') + N' FROM doc.CellValue AS x WITH (FORCESEEK (1 (PeriodKey, TableRowId))) INNER LOOP JOIN rpt.ViewSlot AS m ON m.ViewName = ' + @vnLit
                + N' AND m.ColumnDefId = x.ColumnDefId WHERE x.PeriodKey = r.PeriodKey AND x.TableRowId = r.Id) AS pc' ELSE N'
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
            SET @ownerRows = N'
LEFT HASH JOIN (SELECT c.DocumentId, c.Yr, c.RowKey' + @famAgg + N'
                  FROM rpt.ViewSlot AS fm
                  INNER HASH JOIN (SELECT oi.DocumentId, oi.PeriodKey / 100 AS Yr, oi.PeriodKey, pa.AnchorKey, ow.RowKey, x.ColumnDefId,
                                          x.ValueString, x.ValueNumeric, x.ValueDate, x.ValueBool, x.ValueRegistryEntryId, x.ValueUnitId
                                     FROM doc.TableInstance AS oi
                                     JOIN doc.Document AS od ON od.Id = oi.DocumentId
                                     LEFT JOIN (SELECT ProjectId, PeriodKey / 100 AS Yr, MIN(PeriodKey) AS AnchorKey
                                                  FROM doc.Period GROUP BY ProjectId, PeriodKey / 100) AS pa
                                            ON pa.ProjectId = od.ProjectId AND pa.Yr = oi.PeriodKey / 100
                                     JOIN doc.TableRow AS ow ON ow.PeriodKey = oi.PeriodKey AND ow.TableInstanceId = oi.Id AND ow.IsDeleted = 0
                                     JOIN doc.CellValue AS x ON x.PeriodKey = ow.PeriodKey AND x.TableRowId = ow.Id
                                    WHERE oi.TableDefId = ' + CAST(@id AS nvarchar(10))
                -- ✎ L5: з маршрутизованими обчислюваними власник - лише ОРИГІНАЛ аркуша (MonthRoutedCellStore: OriginalOnly), рядки копії
                -- з тим самим RowKey не змішуються з ним у MAX. Без них текст як до L5.
                + CASE WHEN @rcSlots <> N'' OR @rc = 1 THEN N' AND oi.SheetCopyId IS NULL' ELSE N'' END + N') AS c
                          ON c.ColumnDefId = fm.ColumnDefId
                         AND ((fm.Mo > 0 AND c.PeriodKey % 100 = fm.Mo) OR (fm.Mo = 0 AND c.PeriodKey = c.AnchorKey))
                 WHERE fm.ViewName = ' + @vnLit + N' AND fm.Mo IS NOT NULL
                 GROUP BY c.DocumentId, c.Yr, c.RowKey) AS fam
       ON p.PeriodKind = 0 AND fam.DocumentId = ti.DocumentId AND fam.Yr = ti.PeriodKey / 100 AND fam.RowKey = r.RowKey';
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
OUTER APPLY (SELECT ' + STUFF(@scAggS, 1, 2, N'') + N' FROM doc.CellValue AS x WITH (FORCESEEK (1 (PeriodKey, TableRowId))) INNER LOOP JOIN rpt.ViewSlot AS m ON m.ViewName = ' + @vnLit
                    + N' AND m.ColumnDefId = x.ColumnDefId AND m.Mo IS NOT NULL'
                    + CASE WHEN @rcSlots <> N'' THEN N' AND m.Slot NOT IN (' + STUFF(@rcSlots, 1, 1, N'') + N')' ELSE N'' END
                    + N' WHERE x.PeriodKey = r.PeriodKey AND x.TableRowId = r.Id AND x.IsCalculated = 1) AS sc';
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
        -- ✎ L5b (D-NEW): числа прогонів ВЛАСНИКІВ маршрутизованих Calculated (orv) - ОДИН раз НАБОРОМ по (документ, рік, RowKey), як fam:
        -- екземпляр-оригінал таблиці у періоді-власнику (мапа слотів fm: Mo = місяць екземпляра або 0 = якір року) -> АКТУАЛЬНИЙ прогін ЦЬОГО
        -- періоду (документний > проєктний, правило ReadCurrentAsync / EffectiveRuns) -> результати партиції періоду цього прогону для
        -- прив'язок колонки ({} - уся таблиця). «Свій» > загальний (D-401), TryCombine і найбільший Id прив'язки - як у rv. Рядки без
        -- маршрутизації (не-місячний проєкт, копія аркуша) orv не читають (умова в ON). Ціна: +9 таблиць; не вміщається в ліміт 250 -
        -- orv замінює заглушка NULL (лишається матеріалізоване значення власника).
        SET @orvOn = CASE WHEN @orvPack <> N'' AND @rvIds <> N'' AND @rvPred = 0 AND @n + @extra + 7 + 9 <= 250 THEN 1 ELSE 0 END;
        IF @orvOn = 1
            SET @orvText = N'
LEFT HASH JOIN (SELECT k.DocumentId, k.Yr, k.SourceRowKey' + @orvExprs + N'
                  FROM (SELECT q.DocumentId, q.Yr, q.SourceRowKey' + @orvPack + N'
                          FROM (SELECT t.DocumentId, t.Yr, t.SourceRowKey, t.Slot,
                                       CAST(t.BindingId AS binary(4)) + CAST(CASE WHEN t.Total IS NULL THEN 0 ELSE 1 END AS binary(1))
                                       + CAST(COALESCE(t.Total, 0) AS binary(20)) AS Pack
                                  FROM (SELECT g.DocumentId, g.Yr, g.SourceRowKey, g.BindingId, g.Slot,
                                               CASE WHEN MAX(g.Own) = 1
                                                    THEN CASE WHEN MAX(CASE WHEN g.Own = 1 THEN g.Amb END) = 1 THEN NULL ELSE SUM(CASE WHEN g.Own = 1 THEN g.SubTotal END) END
                                                    ELSE CASE WHEN MAX(CASE WHEN g.Own = 0 THEN g.Amb END) = 1 THEN NULL ELSE SUM(CASE WHEN g.Own = 0 THEN g.SubTotal END) END
                                               END AS Total
                                          FROM (SELECT u.DocumentId, u.Yr, u.SourceRowKey, u.BindingId, u.Slot, u.Own, MIN(u.Value) AS SubTotal,
                                                       CASE WHEN MIN(u.Value) <> MAX(u.Value) OR MIN(u.UnitId) <> MAX(u.UnitId) THEN 1 ELSE 0 END AS Amb
                                                  FROM (SELECT oi.DocumentId, oi.PeriodKey / 100 AS Yr, cr.SourceRowKey, b.Id AS BindingId, fm.Slot,
                                                               cr.SubstanceEntryId, cr.Value, cr.UnitId,
                                                               CASE WHEN cr.TableInstanceId IS NULL THEN 0 ELSE 1 END AS Own
                                                          FROM doc.TableInstance AS oi
                                                          JOIN doc.Document AS od ON od.Id = oi.DocumentId
                                                          LEFT JOIN (SELECT ProjectId, PeriodKey / 100 AS Yr, MIN(PeriodKey) AS AnchorKey
                                                                       FROM doc.Period GROUP BY ProjectId, PeriodKey / 100) AS pa
                                                                 ON pa.ProjectId = od.ProjectId AND pa.Yr = oi.PeriodKey / 100
                                                          JOIN rpt.ViewSlot AS fm ON fm.ViewName = ' + @vnLit + N' AND fm.Mo IS NOT NULL
                                                               AND fm.Slot IN (' + STUFF(@orvSlots, 1, 1, N'') + N')
                                                               AND ((fm.Mo > 0 AND oi.PeriodKey % 100 = fm.Mo) OR (fm.Mo = 0 AND oi.PeriodKey = pa.AnchorKey))' + @ownerState + N'
                                                          JOIN (SELECT bb.Id, bb.ColumnDefId, bb.OutputCode, bb.SetId, mv.Id AS MvId{BPKcol}
                                                                  FROM {BND} AS bb
                                                                  JOIN calc.MethodologyVersion AS mv ON mv.MethodologyId = bb.MethodologyId
                                                                 WHERE bb.IsActive = 1 AND bb.TableDefId = ' + CAST(@id AS nvarchar(10)) + N' AND bb.ColumnDefId IN (' + STUFF(@orvIds, 1, 2, N'') + N')
                                                                   AND REPLACE(bb.MatchJson, CHAR(32), N'''') = N''{}'') AS b
                                                               ON b.ColumnDefId = fm.ColumnDefId AND b.SetId = ' + REPLACE(REPLACE(@held, N'a.ApprovedBindingSetId', N'oa.ApprovedBindingSetId'), N'ti.TableDefId', N'oi.TableDefId') + N'{BPKoi}
                                                          JOIN {RUN} AS ru ON ru.ProjectId = od.ProjectId AND ru.Status = N''Current'' AND ru.PeriodKey = oi.PeriodKey
                                                               AND (ru.DocumentId = od.Id
                                                                    OR (ru.DocumentId IS NULL AND NOT EXISTS (SELECT 1 FROM {RUN} AS ru2
                                                                         WHERE ru2.ProjectId = od.ProjectId AND ru2.Status = N''Current''
                                                                           AND ru2.DocumentId = od.Id AND ru2.PeriodKey = oi.PeriodKey)))
                                                          JOIN {CR} AS cr ON cr.PeriodKey = oi.PeriodKey AND cr.DocumentId = od.Id AND cr.CalculationRunId = ru.Id
                                                               AND cr.MethodologyVersionId = b.MvId AND cr.OutputCode = b.OutputCode
                                                               AND (cr.TableInstanceId = oi.Id OR cr.TableInstanceId IS NULL)
                                                         WHERE oi.TableDefId = ' + CAST(@id AS nvarchar(10)) + N' AND oi.SheetCopyId IS NULL) AS u
                                                 GROUP BY u.DocumentId, u.Yr, u.SourceRowKey, u.BindingId, u.Slot, u.Own, u.SubstanceEntryId) AS g
                                         GROUP BY g.DocumentId, g.Yr, g.SourceRowKey, g.BindingId, g.Slot) AS t) AS q
                         GROUP BY q.DocumentId, q.Yr, q.SourceRowKey) AS k) AS orv
       ON ' + @owner + N' AND orv.DocumentId = ti.DocumentId AND orv.Yr = ti.PeriodKey / 100 AND orv.SourceRowKey = r.RowKey';

        IF @rvIds <> N'' AND @rvPred = 0 AND @n + @extra + 7 <= 250
        BEGIN
            SET @rowApply = N'
CROSS APPLY (SELECT r0.Id, r0.RowKey, r0.Ordinal, r0.PeriodKey' + @rvExprs + N'
             FROM doc.TableRow AS r0
             LEFT HASH JOIN (SELECT q.SourceRowKey' + @rvPack + N'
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
                                                             JOIN calc.MethodologyVersion AS mv ON mv.MethodologyId = bb.MethodologyId
                                                            WHERE bb.IsActive = 1 AND bb.SetId = ' + @held + N'{BPKbb} AND bb.TableDefId = ' + CAST(@id AS nvarchar(10)) + N' AND bb.ColumnDefId IN (' + STUFF(@rvIds, 1, 2, N'') + N')
                                                              AND REPLACE(bb.MatchJson, CHAR(32), N'''') = N''{}'') AS b
                                               ON b.MvId = cr.MethodologyVersionId AND b.OutputCode = cr.OutputCode
                                          WHERE ru.ProjectId = d.ProjectId AND ru.Status = N''Current'' AND ru.PeriodKey = ti.PeriodKey
                                            AND (ru.DocumentId = d.Id
                                                 OR (ru.DocumentId IS NULL AND NOT EXISTS (SELECT 1 FROM {RUN} AS ru2
                                                      WHERE ru2.ProjectId = d.ProjectId AND ru2.Status = N''Current''
                                                        AND ru2.DocumentId = d.Id AND ru2.PeriodKey = ti.PeriodKey)))
                                            AND (cr.TableInstanceId = ti.Id
 OR cr.TableInstanceId IS NULL)) AS u
                                    GROUP BY u.SourceRowKey, u.BindingId, u.ColumnDefId, u.Own, u.SubstanceEntryId) AS g
                              GROUP BY g.SourceRowKey, g.BindingId, g.ColumnDefId) AS t) AS q
                  GROUP BY q.SourceRowKey) AS rvx ON rvx.SourceRowKey = r0.RowKey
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
            -- ✎ L5b: предикатна прив'язка - число періоду перегляду (rv) і в маршрутизованій Calculated (див. вище).
            IF @orvPack <> N''
                SET @joins = @joins + N'
CROSS APPLY (SELECT ' + STUFF(@orvStubRv, 1, 2, N'') + N') AS orv';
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
        SET @fromSql = CASE WHEN @rowApply = N'' AND @tiAp = N'' THEN N'FROM doc.TableInstance AS ti
JOIN doc.TableRow      AS r ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id AND r.IsDeleted = 0
JOIN doc.Document      AS d ON d.Id = ti.DocumentId
JOIN doc.Project       AS p ON p.Id = d.ProjectId' + @stateJoin
            ELSE N'FROM doc.TableInstance AS ti
JOIN doc.Document      AS d ON d.Id = ti.DocumentId
JOIN doc.Project       AS p ON p.Id = d.ProjectId' + @stateJoin + @tiAp + CASE WHEN @rowApply <> N'' THEN @rowApply ELSE N'
JOIN doc.TableRow      AS r ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id AND r.IsDeleted = 0' END END;

        -- ⛔ RS (копії аркушів, людина 03.11): стан подання — СВОЄЇ копії (SheetCopyId екземпляра), номер у групі і назва
        -- «<Назва> N» (мова en, інакше код аркуша; з номером лише коли в групі є копії). Назва аркуша версії — літерал
        -- (опублікована версія незмінна); група шукається за аркушем ЦІЄЇ версії.
        SET @sheetNameLit = N'N''' + REPLACE(COALESCE((SELECT COALESCE(JSON_VALUE(sdn.NameL10n, N'$.en'), sdn.Code)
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
                  MAX(CASE WHEN g.CopyOfId IS NULL THEN g.NameOverrideL10n END) AS NameOverride,
                  MAX(CASE WHEN g.CopyOfId IS NOT NULL THEN 1 ELSE 0 END) AS HasCopies
             FROM doc.DocumentSheet AS g WHERE g.SheetDefId = ', CAST(@sheet AS nvarchar(10)), N' GROUP BY g.DocumentId) AS gsn ON gsn.DocumentId = d.Id');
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

        -- ✎ P5: текст гілки SELECT..WHERE (джерела - підстановками, rpt.fn_ViewBranchSources); вʼюха - гаряча UNION ALL архівна нижче.
        SET @body = CONCAT(N'SELECT p.Id AS _ProjectId, p.Code AS _ProjectCode,
       d.Id AS _DocumentId, d.BusinessKey AS _DocumentKey,
       ', @pkExpr, N' AS _PeriodKey,
       CAST(COALESCE(a.Status, 0) AS tinyint) AS _Status,
       r.Id AS _RowId, r.RowKey AS _RowKey, r.Ordinal AS _RowOrdinal', @select, @copyCols, N'
', @fromSql, N'
LEFT JOIN rpt.fn_RecalculatedAfterSubmission() AS ras ON ras.ApprovalStateId = a.Id
LEFT JOIN doc.DocumentSheet AS dsh ON dsh.Id = ti.SheetCopyId', @sheetGroupJoin, @joins, N'
WHERE ti.TableDefId = ', CAST(@id AS nvarchar(10)),
-- b14 (D-579, review L-7): a PerPeriodInstance table of a YearWithMonthColumns version is year-scoped (all values live in
-- the year anchor); the empty rows mirrored into a lazily created month instance (GET periodKey=202611) are not data.
             CASE WHEN @layout = 3 AND @rc = 1 THEN N'
  AND (ti.PeriodKey = (SELECT MIN(yp.PeriodKey) FROM doc.Period AS yp WHERE yp.ProjectId = d.ProjectId AND yp.PeriodKey / 100 = ti.PeriodKey / 100)
       OR EXISTS (SELECT 1 FROM doc.CellValue AS yc WHERE yc.PeriodKey = r.PeriodKey AND yc.TableRowId = r.Id AND yc.IsEmpty = 0))' ELSE N'' END);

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
            GOTO next_table;
        END

        SET @sql = CONCAT(
N'CREATE OR ALTER VIEW rpt.', QUOTENAME(@view), N'
AS
', @marker, N': ', @header, N'. Не редагувати руками.
', REPLACE(rpt.fn_ViewBranchSources(@body, 0), N'{ISARC}', N'0'), N'
UNION ALL
', REPLACE(rpt.fn_ViewBranchSources(@pcBody, 1), N'{ISARC}', N'1'), N'
  AND NOT EXISTS (SELECT 1 FROM doc.TableInstance AS hot WHERE hot.PeriodKey = ti.PeriodKey AND hot.Id = ti.Id);');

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
                              CAST(CASE WHEN @rc = 1 AND @layout = 0 THEN 1 ELSE 0 END AS tinyint) AS y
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
            INSERT INTO @result VALUES (@id, @view, N'Blocked');
        END
        ELSE IF @existing IS NULL
            INSERT INTO @result VALUES (@id, @view, N'Created');
        ELSE IF @ddl = 1 OR @mapDiff = 1
            INSERT INTO @result VALUES (@id, @view, N'Altered');
        ELSE
            INSERT INTO @result VALUES (@id, @view, N'Unchanged');

next_table:
        FETCH NEXT FROM cur_views INTO @id, @sheet, @header, @view;
    END
    CLOSE cur_views;
    DEALLOCATE cur_views;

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
            EXEC sys.sp_updateextendedproperty @name = @fpName, @value = @fp, @level0type = N'SCHEMA', @level0name = N'rpt';
        ELSE
            EXEC sys.sp_addextendedproperty @name = @fpName, @value = @fp, @level0type = N'SCHEMA', @level0name = N'rpt';
    END TRY
    BEGIN CATCH
        -- нічого: без відбитка наступний старт просто згенерує все.
        SET @fp = @fp;
    END CATCH

    SELECT TableDefId, N'rpt.' + ViewName AS ViewName, Action FROM @result ORDER BY TableDefId;
END;
