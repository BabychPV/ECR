-- tools/calc-streams/apply-streams.sql
-- ✎ calc-pi-2b (integ-calc-pi-2 AC-S): потоки розрахунку з каталогу JSON — ідемпотентно, за кодом потоку.
--
-- Параметри: @Catalog nvarchar(max) — JSON { "streams": [ … ] } (формат — tools/calc-streams/README.md; приклад —
-- tools/calc-streams/example/streams.json); @Mode nvarchar(16) — Shadow | Switch (✎ fx-calc-streams-live-ready AC-3).
-- Запускає Apply-CalcStreams.ps1 (або будь-який клієнт із обома параметрами).
--
-- Що робить для кожного потоку:
--   * шукає джерело (ext.DataSource.Code), сутність (ext.SourceEntity.Code у джерелі) і методологію (calc.Methodology.Code;
--     "methodology": null — довідковий потік). Чогось немає — потік ПРОПУСКАЄТЬСЯ (рядок Skipped з причиною), решта йде далі;
--   * ✎ fx-calc-streams-live-ready (AC-3) ЦІЛЬ запису:
--       Shadow (типово) — наявний суб'єкт із тим самим кодом, що НЕ є потоком (старий розрахунок із запитом на кожен прогін,
--         як живі 11–15), не чіпається: потік пишеться ТІНЬОВИМ суб'єктом <code>_PI і рахується з PI паралельно;
--         наявний потік чи відсутній код — пишеться під своїм кодом;
--       Switch (окремий крок ПІСЛЯ зеленої звірки паритету, DESIGN §8) — пишеться під своїм кодом (старий суб'єкт стає
--         потоком), а тіньовий <code>_PI вимикається (IsActive = 0);
--   * MERGE calc.CalcSubject за кодом цілі: налаштування потоку і ЗАПИТ ("query" → SourceQuery; немає — '' = типовий запит
--     вʼюхи; ✎ AC-1: запит — у визначенні потоку, а не в Secrets); SourceProjectId НЕ чіпає — крім тіньового <code>_PI
--     (✎ fx-shadow-stream-binding): він бере SourceProjectId старого суб'єкта (проєкт документів DOCVALUE, HSE400 для FG),
--     і порожній SourceProjectId уже записаної тіні заповнюється так само; інакше FG-методології відхиляють кожен рядок;
--     ✎ project-window (§7.7): запуск читає проєкт DOCVALUE із записів на рік (calc.CalcSubjectSourceProject) — тінь бере й
--     записи років старого суб'єкта (відсутні роки);
--   * слоти, правила методології, правила дозволу й колонки вʼюхи — заміна цілком (як збереження з екрана потоку);
--   * ✎ AC-3: "projects": [ { "code", "offsetBeforeDays", "offsetAfterDays", "filters": [ … ] } ] — звʼязки з проєктами
--     заміна цілком; ключа "projects" немає — звʼязки НЕ чіпає (їх веде адміністратор на екрані потоку);
--   * ✎ project-window (§7.3): «один потік — один об'єкт» — потік ПРОПУСКАЄТЬСЯ, якщо серед проєктів його прив'язок є пара з
--     перетином дат або в різних поясах і хоча б один із двох має doc.Project.StreamEnforcement = 1 (довідкові — без перевірки);
--   * наприкінці — rpt.usp_GenerateCalcSubjectViews для кожного застосованого потоку.
-- Повторний запуск того самого каталогу нічого не змінює (Action = Unchanged).
-- Результат: (Code, CalcSubjectId, Action ∈ Inserted|Updated|Unchanged|Skipped, Message).
SET NOCOUNT ON;
SET XACT_ABORT ON;

IF @Mode IS NULL OR @Mode NOT IN (N'Shadow', N'Switch')
    THROW 50001, N'@Mode must be Shadow or Switch.', 1;

DECLARE @out TABLE (Code nvarchar(128) NOT NULL, CalcSubjectId int NULL, Action nvarchar(16) NOT NULL, Message nvarchar(2000) NULL);

DECLARE @s TABLE (
    Ordinal int NOT NULL PRIMARY KEY, Code nvarchar(128) NOT NULL, Name nvarchar(400) NOT NULL,
    DataSource nvarchar(128) NOT NULL, SourceEntity nvarchar(256) NOT NULL, Methodology nvarchar(128) NULL,
    Grain nvarchar(16) NOT NULL, KeyColumns nvarchar(800) NOT NULL, DateColumn nvarchar(256) NULL,
    EventIdColumn nvarchar(256) NOT NULL, ModifiedColumn nvarchar(256) NULL, RangeColumn nvarchar(256) NULL,
    ScheduleCron nvarchar(128) NULL, PermitFormColumn nvarchar(256) NULL, PermitTypeCode nvarchar(128) NULL,
    UnpackKind nvarchar(16) NULL, UnpackColumnPattern nvarchar(256) NULL, UnpackSeparator nvarchar(8) NULL,
    UnpackDropWithoutSeparator bit NULL, UnpackKeySlots nvarchar(400) NULL, IsActive bit NULL, Body nvarchar(max) NOT NULL,
    Query nvarchar(max) NULL);

INSERT INTO @s
SELECT CAST(j.[key] AS int), x.Code, COALESCE(x.Name, x.Code), x.DataSource, x.SourceEntity, x.Methodology,
       COALESCE(x.Grain, N'Event'),
       STUFF((SELECT N';' + LTRIM(RTRIM(k.[value]))   -- FOR XML, не STRING_AGG: підлога сервера — 2016 SP1 (D-101)
                FROM OPENJSON(j.[value], N'$.keyColumns') AS k ORDER BY CAST(k.[key] AS int)
                FOR XML PATH(''), TYPE).value(N'.', N'nvarchar(800)'), 1, 1, N''),
       x.DateColumn, x.EventIdColumn, x.ModifiedColumn, x.RangeColumn, x.ScheduleCron, x.PermitFormColumn, x.PermitTypeCode,
       x.UnpackKind, x.UnpackColumnPattern, x.UnpackSeparator, x.UnpackDropWithoutSeparator, x.UnpackKeySlots, x.IsActive, j.[value],
       NULLIF(LTRIM(RTRIM(x.Query)), N'')
  FROM OPENJSON(@Catalog, N'$.streams') AS j
 CROSS APPLY OPENJSON(j.[value]) WITH (
        Code nvarchar(128) N'$.code', Name nvarchar(400) N'$.name', DataSource nvarchar(128) N'$.dataSource',
        SourceEntity nvarchar(256) N'$.sourceEntity', Methodology nvarchar(128) N'$.methodology', Grain nvarchar(16) N'$.grain',
        DateColumn nvarchar(256) N'$.dateColumn', EventIdColumn nvarchar(256) N'$.eventIdColumn',
        ModifiedColumn nvarchar(256) N'$.modifiedColumn', RangeColumn nvarchar(256) N'$.rangeColumn',
        ScheduleCron nvarchar(128) N'$.scheduleCron', PermitFormColumn nvarchar(256) N'$.permitFormColumn',
        PermitTypeCode nvarchar(128) N'$.permitTypeCode', UnpackKind nvarchar(16) N'$.unpack.kind',
        UnpackColumnPattern nvarchar(256) N'$.unpack.columnPattern', UnpackSeparator nvarchar(8) N'$.unpack.separator',
        UnpackDropWithoutSeparator bit N'$.unpack.dropWithoutSeparator', UnpackKeySlots nvarchar(400) N'$.unpack.keySlots',
        IsActive bit N'$.isActive', Query nvarchar(max) N'$.query') AS x;

DECLARE @ord int = (SELECT MIN(Ordinal) FROM @s);
DECLARE @applied TABLE (Id int NOT NULL);
-- ✎ project-window (етап 4, §7.3): проєкти прив'язок потоку ПІСЛЯ запису — для правила «один потік — один об'єкт».
DECLARE @bind TABLE (Id int NOT NULL PRIMARY KEY, Code nvarchar(64) NOT NULL, PeriodStart date NOT NULL, PeriodEnd date NOT NULL,
                     TimeZoneId nvarchar(128) NOT NULL, Enforced bit NOT NULL);

WHILE @ord IS NOT NULL
BEGIN
    DECLARE @code nvarchar(128), @body nvarchar(max), @ds int, @ent int, @met int, @mcode nvarchar(128), @why nvarchar(2000) = NULL,
            @id int, @before nvarchar(max), @after nvarchar(max), @grain tinyint, @unpack tinyint,
            @target nvarchar(128), @shadowOf nvarchar(128) = NULL, @query nvarchar(max), @links bit, @note nvarchar(400) = NULL,
            @shadowProject int = NULL, @shadowOfId int = NULL, @shadows int = 0;
    SELECT @code = LTRIM(RTRIM(Code)), @body = Body, @mcode = Methodology, @query = Query FROM @s WHERE Ordinal = @ord;
    SET @links = CASE WHEN JSON_QUERY(@body, N'$.projects') IS NOT NULL THEN 1 ELSE 0 END;

    -- ✎ AC-3: ціль запису. Shadow не чіпає старий суб'єкт (не потік) — потік іде в <code>_PI.
    SET @target = @code;
    IF @Mode = N'Shadow' AND EXISTS (SELECT 1 FROM calc.CalcSubject WHERE Code = @code AND SourceEntityId IS NULL)
    BEGIN
        -- F198: the shadow is found by its mark (ShadowOfId), whatever its code is; only a new one gets the name <code>_PI.
        SELECT @shadowOf = @code, @shadowOfId = (SELECT Id FROM calc.CalcSubject WHERE Code = @code);
        SET @shadows = (SELECT COUNT(*) FROM calc.CalcSubject WHERE ShadowOfId = @shadowOfId);
        SET @target = COALESCE((SELECT MIN(Code) FROM calc.CalcSubject WHERE ShadowOfId = @shadowOfId), CONCAT(@code, N'_PI'));
    END
    -- ✎ fx-shadow-stream-binding: тінь рахує ту саму методологію, що й старий суб'єкт, — і з тим самим проєктом DOCVALUE.
    IF @shadowOf IS NOT NULL
        SET @shadowProject = (SELECT SourceProjectId FROM calc.CalcSubject WHERE Code = @shadowOf);

    SELECT @ds = d.Id FROM ext.DataSource AS d JOIN @s AS s ON s.Ordinal = @ord AND d.Code = s.DataSource;
    SELECT @ent = e.Id FROM ext.SourceEntity AS e JOIN @s AS s ON s.Ordinal = @ord AND e.DataSourceId = @ds AND e.Code = s.SourceEntity;
    SET @met = (SELECT m.Id FROM calc.Methodology AS m WHERE @mcode IS NOT NULL AND m.Code = @mcode);
    SELECT @grain = CASE s.Grain WHEN N'Event' THEN 1 WHEN N'Day' THEN 2 WHEN N'Month' THEN 3 END,
           @unpack = CASE COALESCE(s.UnpackKind, N'None') WHEN N'None' THEN 0 WHEN N'SplitSlots' THEN 1 END
      FROM @s AS s WHERE s.Ordinal = @ord;

    SET @why = CASE
        WHEN @code IS NULL OR @code = N'' THEN N'code is empty'
        -- A shadow stream (out of the reports and the approval) is not changed by the catalogue, whatever its code is.
        WHEN EXISTS (SELECT 1 FROM calc.CalcSubject WHERE Code = @code AND ShadowOfId IS NOT NULL)
             THEN (SELECT CONCAT(N'stream ', @code, N' is a shadow of ', b.Code, N': clear its "Shadow of" first')
                     FROM calc.CalcSubject AS c JOIN calc.CalcSubject AS b ON b.Id = c.ShadowOfId WHERE c.Code = @code)
        WHEN @shadows > 1 THEN CONCAT(@code, N' has several shadows: keep one and clear "Shadow of" of the others')
        WHEN @shadowOf IS NOT NULL AND EXISTS (SELECT 1 FROM calc.CalcSubject WHERE Code = @target AND (ShadowOfId IS NULL OR ShadowOfId <> @shadowOfId))
             THEN CONCAT(N'stream ', @target, N' exists and is not marked as the shadow of ', @code, N': set its "Shadow of" first')
        WHEN @ds IS NULL THEN N'data source not found'
        WHEN @ent IS NULL THEN N'source entity not found in the data source'
        WHEN @mcode IS NOT NULL AND @met IS NULL THEN CONCAT(N'methodology ', @mcode, N' not found')
        WHEN @mcode IS NULL AND COL_LENGTH(N'calc.CalcSubject', N'MethodologyId') IS NOT NULL
             AND COLUMNPROPERTY(OBJECT_ID(N'calc.CalcSubject'), N'MethodologyId', 'AllowsNull') = 0
             THEN N'reference streams (no methodology) need the CalcSubjectReferenceStreams migration'
        WHEN @grain IS NULL THEN N'grain must be Event, Day or Month'
        WHEN @unpack IS NULL THEN N'unpack.kind must be None or SplitSlots'
        WHEN LEN(@target) > 64 THEN CONCAT(N'stream code ', @target, N' is longer than 64')
        WHEN @query IS NOT NULL AND (CHARINDEX(N'@PeriodStart', @query) = 0 OR CHARINDEX(N'@PeriodEnd', @query) = 0)
             THEN N'query must use @PeriodStart and @PeriodEnd'
    END;

    -- Частини потоку перевіряються ДО запису: невідома операція, вид колонки чи код методології правила рядка — потік
    -- пропускається з причиною (не мовчазна підміна методологією потоку), решта каталогу йде далі.
    IF @why IS NULL
        SET @why = (
            SELECT TOP (1) Why FROM (
                SELECT CONCAT(N'rowMethodologies[', j.[key], N']: op ', COALESCE(x.Op, N'(none)'), N' is unknown') AS Why, 1 AS o, CAST(j.[key] AS int) AS k
                  FROM OPENJSON(@body, N'$.rowMethodologies') AS j
                 CROSS APPLY OPENJSON(j.[value]) WITH (Op nvarchar(16) N'$.op') AS x
                 WHERE x.Op IS NULL OR x.Op NOT IN (N'Equals', N'StartsWith', N'Contains', N'IsEmpty', N'Any')
                UNION ALL
                SELECT CONCAT(N'rowMethodologies[', j.[key], N']: methodology ', x.Methodology, N' not found'), 2, CAST(j.[key] AS int)
                  FROM OPENJSON(@body, N'$.rowMethodologies') AS j
                 CROSS APPLY OPENJSON(j.[value]) WITH (Methodology nvarchar(128) N'$.methodology') AS x
                 WHERE x.Methodology IS NOT NULL AND NOT EXISTS (SELECT 1 FROM calc.Methodology AS m WHERE m.Code = x.Methodology)
                UNION ALL
                SELECT CONCAT(N'rowMethodologies[', j.[key], N']: no methodology and the stream has none'), 3, CAST(j.[key] AS int)
                  FROM OPENJSON(@body, N'$.rowMethodologies') AS j
                 CROSS APPLY OPENJSON(j.[value]) WITH (Methodology nvarchar(128) N'$.methodology') AS x
                 WHERE x.Methodology IS NULL AND @met IS NULL
                UNION ALL
                SELECT CONCAT(N'permitRules[', j.[key], N']: op ', COALESCE(x.Op, N'(none)'), N' is unknown'), 4, CAST(j.[key] AS int)
                  FROM OPENJSON(@body, N'$.permitRules') AS j
                 CROSS APPLY OPENJSON(j.[value]) WITH (Op nvarchar(16) N'$.op') AS x
                 WHERE x.Op IS NULL OR x.Op NOT IN (N'Equals', N'StartsWith', N'Contains', N'IsEmpty', N'Any')
                UNION ALL
                SELECT CONCAT(N'permitRules[', j.[key], N']: flag is empty'), 5, CAST(j.[key] AS int)
                  FROM OPENJSON(@body, N'$.permitRules') AS j
                 CROSS APPLY OPENJSON(j.[value]) WITH (Flag nvarchar(256) N'$.flag') AS x
                 WHERE NULLIF(LTRIM(RTRIM(x.Flag)), N'') IS NULL
                UNION ALL
                SELECT CONCAT(N'viewColumns[', j.[key], N']: kind ', COALESCE(x.Kind, N'(none)'), N' is unknown'), 6, CAST(j.[key] AS int)
                  FROM OPENJSON(@body, N'$.viewColumns') AS j
                 CROSS APPLY OPENJSON(j.[value]) WITH (Kind nvarchar(16) N'$.kind') AS x
                 WHERE x.Kind IS NULL OR x.Kind NOT IN (N'Input', N'Output', N'Permit', N'Service')
                UNION ALL
                SELECT CONCAT(N'viewColumns[', j.[key], N']: dataType ', x.DataType, N' is unknown'), 7, CAST(j.[key] AS int)
                  FROM OPENJSON(@body, N'$.viewColumns') AS j
                 CROSS APPLY OPENJSON(j.[value]) WITH (DataType nvarchar(32) N'$.dataType') AS x
                 WHERE x.DataType IS NOT NULL AND x.DataType NOT IN (N'Text', N'Number', N'Date')
                UNION ALL
                SELECT CONCAT(N'slots[', j.[key], N']: dataType ', x.DataType, N' is unknown'), 8, CAST(j.[key] AS int)
                  FROM OPENJSON(@body, N'$.slots') AS j
                 CROSS APPLY OPENJSON(j.[value]) WITH (DataType nvarchar(32) N'$.dataType') AS x
                 WHERE x.DataType IS NOT NULL AND x.DataType NOT IN (N'Text', N'Number', N'Date')
                UNION ALL
                SELECT CONCAT(N'projects[', j.[key], N']: project ', COALESCE(x.Code, N'(none)'), N' not found'), 9, CAST(j.[key] AS int)
                  FROM OPENJSON(@body, N'$.projects') AS j
                 CROSS APPLY OPENJSON(j.[value]) WITH (Code nvarchar(64) N'$.code') AS x
                 WHERE NOT EXISTS (SELECT 1 FROM doc.Project AS p WHERE p.Code = x.Code)
                UNION ALL
                SELECT CONCAT(N'projects[', j.[key], N']: offsets must be 0..366'), 10, CAST(j.[key] AS int)
                  FROM OPENJSON(@body, N'$.projects') AS j
                 CROSS APPLY OPENJSON(j.[value]) WITH (B int N'$.offsetBeforeDays', A int N'$.offsetAfterDays') AS x
                 WHERE COALESCE(x.B, 0) NOT BETWEEN 0 AND 366 OR COALESCE(x.A, 0) NOT BETWEEN 0 AND 366
                UNION ALL
                SELECT CONCAT(N'projects[', j.[key], N'].filters[', f.[key], N']: op ', COALESCE(y.Op, N'(none)'), N' is unknown'), 11,
                       CAST(j.[key] AS int) * 1000 + CAST(f.[key] AS int)
                  FROM OPENJSON(@body, N'$.projects') AS j
                 CROSS APPLY OPENJSON(j.[value], N'$.filters') AS f
                 CROSS APPLY OPENJSON(f.[value]) WITH (Op nvarchar(16) N'$.op') AS y
                 WHERE y.Op IS NULL OR y.Op NOT IN (N'Equals', N'StartsWith', N'Contains', N'IsEmpty', N'Any')
                UNION ALL
                SELECT CONCAT(N'projects[', j.[key], N']: project ', x.Code, N' is listed twice'), 12, CAST(j.[key] AS int)
                  FROM OPENJSON(@body, N'$.projects') AS j
                 CROSS APPLY OPENJSON(j.[value]) WITH (Code nvarchar(64) N'$.code') AS x
                 WHERE (SELECT COUNT(*) FROM OPENJSON(@body, N'$.projects') WITH (Code nvarchar(64) N'$.code') AS z WHERE z.Code = x.Code) > 1
            ) AS bad ORDER BY o, k);

    -- ✎ project-window (етап 4, §7.3; рішення 12-A): «один потік — один об'єкт» — та сама логіка, що StreamBindingRule у C#
    -- (CalcSubjectStreamService.EnsureOneObjectAsync). Проєкти прив'язок після запису (каталог називає "projects" — вони,
    -- інакше чинні прив'язки цілі) перевіряються парами за зростанням Id: пара рахується, лише коли ХОЧА Б ОДИН із двох
    -- проєктів має StreamEnforcement = 1; спершу перетин ДАТ (PeriodStart…PeriodEnd, без зміщень), потім різні пояси.
    -- Довідковий потік (без методології потоку й без методологій у правилах рядка) не перевіряється.
    DELETE FROM @bind;
    IF @why IS NULL
       AND NOT (@met IS NULL AND NOT EXISTS (SELECT 1 FROM OPENJSON(@body, N'$.rowMethodologies')
                                                WITH (Methodology nvarchar(128) N'$.methodology') AS x
                                               WHERE x.Methodology IS NOT NULL))
    BEGIN
        IF @links = 1
            INSERT INTO @bind (Id, Code, PeriodStart, PeriodEnd, TimeZoneId, Enforced)
            SELECT p.Id, p.Code, p.PeriodStart, p.PeriodEnd, p.TimeZoneId, CASE WHEN p.StreamEnforcement = 1 THEN 1 ELSE 0 END
              FROM doc.Project AS p
             WHERE p.Code IN (SELECT x.Code FROM OPENJSON(@body, N'$.projects') WITH (Code nvarchar(64) N'$.code') AS x);
        ELSE
            INSERT INTO @bind (Id, Code, PeriodStart, PeriodEnd, TimeZoneId, Enforced)
            SELECT p.Id, p.Code, p.PeriodStart, p.PeriodEnd, p.TimeZoneId, CASE WHEN p.StreamEnforcement = 1 THEN 1 ELSE 0 END
              FROM calc.CalcSubjectProject AS l
              JOIN calc.CalcSubject AS c ON c.Id = l.CalcSubjectId AND c.Code = @target
              JOIN doc.Project AS p ON p.Id = l.ProjectId;

        SET @why = (
            SELECT TOP (1) CONCAT(
                       N'projects ', a.Code, N' and ', b.Code,
                       CASE WHEN a.PeriodStart <= b.PeriodEnd AND b.PeriodStart <= a.PeriodEnd
                            THEN N' have overlapping dates' ELSE N' are in different time zones' END,
                       N': one stream — one object (StreamEnforcement)')
              FROM @bind AS a
              JOIN @bind AS b ON a.Id < b.Id
             WHERE (a.Enforced = 1 OR b.Enforced = 1)
               AND ((a.PeriodStart <= b.PeriodEnd AND b.PeriodStart <= a.PeriodEnd) OR UPPER(a.TimeZoneId) <> UPPER(b.TimeZoneId))
             ORDER BY a.Id, b.Id);
    END

    IF @why IS NOT NULL
    BEGIN
        INSERT INTO @out VALUES (COALESCE(@target, @code, N''), NULL, N'Skipped', @why);
    END
    ELSE
    BEGIN
        BEGIN TRANSACTION;
        SET @id = (SELECT Id FROM calc.CalcSubject WITH (UPDLOCK, HOLDLOCK) WHERE Code = @target);
        -- The search by code locks only the index of codes; a save on the page holds the row by its Id, so it is taken by Id too.
        SET @id = (SELECT Id FROM calc.CalcSubject WITH (UPDLOCK, HOLDLOCK, FORCESEEK) WHERE Id = @id);

        -- Знімок «до» (налаштування + частини) — щоб розрізнити Updated і Unchanged.
        SET @before = (SELECT c.Name, c.DataSourceId, c.SourceEntityId, c.MethodologyId, c.Grain, c.RowKeyColumns, c.DateColumn,
                              c.EventIdColumn, c.ModifiedColumn, c.RangeColumn, c.ScheduleCron, c.PermitFormColumn, c.PermitTypeCode,
                              c.UnpackKind, c.UnpackColumnPattern, c.UnpackSeparator, c.UnpackDropWithoutSeparator, c.UnpackKeySlots,
                              c.IsActive, c.SourceQuery, c.SourceProjectId,
                              (SELECT ProjectId, OffsetBeforeDays, OffsetAfterDays,
                                      (SELECT Ordinal, [Column], Op, Value FROM calc.CalcSubjectProjectFilter AS f
                                        WHERE f.CalcSubjectId = c.Id AND f.ProjectId = l.ProjectId ORDER BY Ordinal FOR JSON PATH) AS f
                                 FROM calc.CalcSubjectProject AS l WHERE l.CalcSubjectId = c.Id ORDER BY ProjectId FOR JSON PATH) AS pl,
                              (SELECT [Year], ProjectId FROM calc.CalcSubjectSourceProject WHERE CalcSubjectId = c.Id ORDER BY [Year] FOR JSON PATH) AS sp,
                              (SELECT Ordinal, Name, DataType FROM calc.CalcSubjectSlot WHERE CalcSubjectId = c.Id ORDER BY Ordinal FOR JSON PATH) AS sl,
                              (SELECT Ordinal, [Column], Op, Value, MethodologyId FROM calc.CalcSubjectMethodologyRule WHERE CalcSubjectId = c.Id ORDER BY Ordinal FOR JSON PATH) AS mr,
                              (SELECT Ordinal, Op, Value, PermitFlagField FROM calc.CalcSubjectPermitRule WHERE CalcSubjectId = c.Id ORDER BY Ordinal FOR JSON PATH) AS pr,
                              (SELECT Ordinal, Kind, SourceName, ColumnName, DataType, IsVisible FROM calc.CalcSubjectViewColumn WHERE CalcSubjectId = c.Id ORDER BY Ordinal FOR JSON PATH) AS vc
                         FROM calc.CalcSubject AS c WHERE c.Id = @id FOR JSON PATH, WITHOUT_ARRAY_WRAPPER);

        MERGE calc.CalcSubject WITH (HOLDLOCK) AS t
        USING (SELECT * FROM @s WHERE Ordinal = @ord) AS s ON t.Code = @target
        WHEN MATCHED THEN UPDATE SET
            Name = CASE WHEN @shadowOf IS NULL THEN s.Name ELSE LEFT(CONCAT(s.Name, N' (PI shadow)'), 200) END,
            SourceQuery = COALESCE(@query, N''), DataSourceId = @ds, SourceEntityId = @ent, MethodologyId = @met, Grain = @grain, RowKeyColumns = s.KeyColumns,
            DateColumn = s.DateColumn, EventIdColumn = s.EventIdColumn, ModifiedColumn = s.ModifiedColumn, RangeColumn = s.RangeColumn,
            ScheduleCron = s.ScheduleCron, PermitFormColumn = s.PermitFormColumn, PermitTypeCode = s.PermitTypeCode, UnpackKind = @unpack,
            UnpackColumnPattern = s.UnpackColumnPattern, UnpackSeparator = s.UnpackSeparator,
            UnpackDropWithoutSeparator = COALESCE(s.UnpackDropWithoutSeparator, 0), UnpackKeySlots = s.UnpackKeySlots,
            IsActive = COALESCE(s.IsActive, 1),
            SourceProjectId = CASE WHEN @shadowOf IS NOT NULL AND t.SourceProjectId IS NULL THEN @shadowProject ELSE t.SourceProjectId END
        WHEN NOT MATCHED THEN INSERT (
            Code, Name, DataSourceId, SourceQuery, RowKeyColumns, DateColumn, MethodologyId, Grain, SourceProjectId, ShadowOfId, IsActive,
            EventIdColumn, ModifiedColumn, PermitFormColumn, PermitTypeCode, RangeColumn, ScheduleCron, SourceEntityId,
            UnpackColumnPattern, UnpackDropWithoutSeparator, UnpackKeySlots, UnpackKind, UnpackSeparator)
        VALUES (
            @target, CASE WHEN @shadowOf IS NULL THEN s.Name ELSE LEFT(CONCAT(s.Name, N' (PI shadow)'), 200) END, @ds,
            COALESCE(@query, N''), s.KeyColumns, s.DateColumn, @met, @grain, @shadowProject, @shadowOfId, COALESCE(s.IsActive, 1),
            s.EventIdColumn, s.ModifiedColumn, s.PermitFormColumn, s.PermitTypeCode, s.RangeColumn, s.ScheduleCron, @ent,
            s.UnpackColumnPattern, COALESCE(s.UnpackDropWithoutSeparator, 0), s.UnpackKeySlots, @unpack, s.UnpackSeparator);

        DECLARE @new bit = CASE WHEN @id IS NULL THEN 1 ELSE 0 END;
        SET @id = (SELECT Id FROM calc.CalcSubject WHERE Code = @target);

        -- ✎ project-window (етап 4, §7.7): запуск бере проєкт DOCVALUE із запису на РІК (calc.CalcSubjectSourceProject), а не
        -- зі старої колонки. Тінь бере записи років старого суб'єкта (лише відсутні роки — свої не переписує).
        IF @shadowOf IS NOT NULL
            INSERT INTO calc.CalcSubjectSourceProject (CalcSubjectId, [Year], ProjectId)
            SELECT @id, o.[Year], o.ProjectId
              FROM calc.CalcSubjectSourceProject AS o
              JOIN calc.CalcSubject AS old ON old.Id = o.CalcSubjectId AND old.Code = @shadowOf
             WHERE NOT EXISTS (SELECT 1 FROM calc.CalcSubjectSourceProject AS x WHERE x.CalcSubjectId = @id AND x.[Year] = o.[Year]);

        DELETE FROM calc.CalcSubjectSlot WHERE CalcSubjectId = @id;
        DELETE FROM calc.CalcSubjectMethodologyRule WHERE CalcSubjectId = @id;
        DELETE FROM calc.CalcSubjectPermitRule WHERE CalcSubjectId = @id;
        DELETE FROM calc.CalcSubjectViewColumn WHERE CalcSubjectId = @id;

        INSERT INTO calc.CalcSubjectSlot (CalcSubjectId, Ordinal, Name, DataType)
        SELECT @id, CAST(j.[key] AS smallint), x.Name, COALESCE(x.DataType, N'Text')
          FROM OPENJSON(@body, N'$.slots') AS j
         CROSS APPLY OPENJSON(j.[value]) WITH (Name nvarchar(256) N'$.name', DataType nvarchar(32) N'$.dataType') AS x;

        INSERT INTO calc.CalcSubjectMethodologyRule (CalcSubjectId, Ordinal, [Column], Op, Value, MethodologyId)
        SELECT @id, CAST(j.[key] AS smallint), x.[Column],
               CASE x.Op WHEN N'Equals' THEN 1 WHEN N'StartsWith' THEN 2 WHEN N'Contains' THEN 3 WHEN N'IsEmpty' THEN 4 WHEN N'Any' THEN 5 END,
               x.Value, CASE WHEN x.Methodology IS NULL THEN @met ELSE m.Id END   -- невідомий код відсіяно вище
          FROM OPENJSON(@body, N'$.rowMethodologies') AS j
         CROSS APPLY OPENJSON(j.[value]) WITH (
                [Column] nvarchar(256) N'$.column', Op nvarchar(16) N'$.op', Value nvarchar(400) N'$.value',
                Methodology nvarchar(128) N'$.methodology') AS x
          LEFT JOIN calc.Methodology AS m ON m.Code = x.Methodology;

        INSERT INTO calc.CalcSubjectPermitRule (CalcSubjectId, Ordinal, Op, Value, PermitFlagField)
        SELECT @id, CAST(j.[key] AS smallint),
               CASE x.Op WHEN N'Equals' THEN 1 WHEN N'StartsWith' THEN 2 WHEN N'Contains' THEN 3 WHEN N'IsEmpty' THEN 4 WHEN N'Any' THEN 5 END,
               x.Value, x.Flag
          FROM OPENJSON(@body, N'$.permitRules') AS j
         CROSS APPLY OPENJSON(j.[value]) WITH (Op nvarchar(16) N'$.op', Value nvarchar(400) N'$.value', Flag nvarchar(256) N'$.flag') AS x;

        INSERT INTO calc.CalcSubjectViewColumn (CalcSubjectId, Ordinal, Kind, SourceName, ColumnName, DataType, IsVisible)
        SELECT @id, CAST(j.[key] AS smallint),
               CASE x.Kind WHEN N'Input' THEN 1 WHEN N'Output' THEN 2 WHEN N'Permit' THEN 3 WHEN N'Service' THEN 4 END,
               x.SourceName, COALESCE(x.ColumnName, x.SourceName), COALESCE(x.DataType, N'Text'), COALESCE(x.IsVisible, 1)
          FROM OPENJSON(@body, N'$.viewColumns') AS j
         CROSS APPLY OPENJSON(j.[value]) WITH (
                Kind nvarchar(16) N'$.kind', SourceName nvarchar(256) N'$.source', ColumnName nvarchar(256) N'$.name',
                DataType nvarchar(32) N'$.dataType', IsVisible bit N'$.visible') AS x;

        -- ✎ AC-3: звʼязки з проєктами з каталогу (заміна цілком), лише якщо каталог їх називає.
        IF @links = 1
        BEGIN
            DELETE FROM calc.CalcSubjectProjectFilter WHERE CalcSubjectId = @id;
            DELETE FROM calc.CalcSubjectProject WHERE CalcSubjectId = @id;
            INSERT INTO calc.CalcSubjectProject (CalcSubjectId, ProjectId, OffsetBeforeDays, OffsetAfterDays)
            SELECT @id, p.Id, COALESCE(x.B, 0), COALESCE(x.A, 0)
              FROM OPENJSON(@body, N'$.projects') AS j
             CROSS APPLY OPENJSON(j.[value]) WITH (Code nvarchar(64) N'$.code', B smallint N'$.offsetBeforeDays', A smallint N'$.offsetAfterDays') AS x
              JOIN doc.Project AS p ON p.Code = x.Code;
            INSERT INTO calc.CalcSubjectProjectFilter (CalcSubjectId, ProjectId, Ordinal, [Column], Op, Value)
            SELECT @id, p.Id, CAST(f.[key] AS smallint), y.[Column],
                   CASE y.Op WHEN N'Equals' THEN 1 WHEN N'StartsWith' THEN 2 WHEN N'Contains' THEN 3 WHEN N'IsEmpty' THEN 4 WHEN N'Any' THEN 5 END,
                   y.Value
              FROM OPENJSON(@body, N'$.projects') AS j
             CROSS APPLY OPENJSON(j.[value]) WITH (Code nvarchar(64) N'$.code') AS x
              JOIN doc.Project AS p ON p.Code = x.Code
             CROSS APPLY OPENJSON(j.[value], N'$.filters') AS f
             CROSS APPLY OPENJSON(f.[value]) WITH ([Column] nvarchar(256) N'$.column', Op nvarchar(16) N'$.op', Value nvarchar(400) N'$.value') AS y;
        END

        -- ✎ AC-3: Switch — старий суб'єкт став потоком; тіньовий <code>_PI більше не рахується.
        IF @Mode = N'Switch'
        BEGIN
            DECLARE @off TABLE (Code nvarchar(64) NOT NULL);
            DELETE FROM @off;
            UPDATE calc.CalcSubject SET IsActive = 0 OUTPUT inserted.Code INTO @off WHERE ShadowOfId = @id AND IsActive = 1;
            IF EXISTS (SELECT 1 FROM @off)
                SET @note = LEFT(STUFF((SELECT CONCAT(N', shadow ', Code, N' deactivated') FROM @off ORDER BY Code
                                           FOR XML PATH(''), TYPE).value(N'.', N'nvarchar(max)'), 1, 2, N''), 400);
        END
        ELSE IF @shadowOf IS NOT NULL
            SET @note = CONCAT(N'shadow of ', @shadowOf, N' (not touched); switch with -Mode Switch after green parity');

        SET @after = (SELECT c.Name, c.DataSourceId, c.SourceEntityId, c.MethodologyId, c.Grain, c.RowKeyColumns, c.DateColumn,
                             c.EventIdColumn, c.ModifiedColumn, c.RangeColumn, c.ScheduleCron, c.PermitFormColumn, c.PermitTypeCode,
                             c.UnpackKind, c.UnpackColumnPattern, c.UnpackSeparator, c.UnpackDropWithoutSeparator, c.UnpackKeySlots,
                             c.IsActive, c.SourceQuery, c.SourceProjectId,
                             (SELECT ProjectId, OffsetBeforeDays, OffsetAfterDays,
                                     (SELECT Ordinal, [Column], Op, Value FROM calc.CalcSubjectProjectFilter AS f
                                       WHERE f.CalcSubjectId = c.Id AND f.ProjectId = l.ProjectId ORDER BY Ordinal FOR JSON PATH) AS f
                                FROM calc.CalcSubjectProject AS l WHERE l.CalcSubjectId = c.Id ORDER BY ProjectId FOR JSON PATH) AS pl,
                             (SELECT [Year], ProjectId FROM calc.CalcSubjectSourceProject WHERE CalcSubjectId = c.Id ORDER BY [Year] FOR JSON PATH) AS sp,
                             (SELECT Ordinal, Name, DataType FROM calc.CalcSubjectSlot WHERE CalcSubjectId = c.Id ORDER BY Ordinal FOR JSON PATH) AS sl,
                             (SELECT Ordinal, [Column], Op, Value, MethodologyId FROM calc.CalcSubjectMethodologyRule WHERE CalcSubjectId = c.Id ORDER BY Ordinal FOR JSON PATH) AS mr,
                             (SELECT Ordinal, Op, Value, PermitFlagField FROM calc.CalcSubjectPermitRule WHERE CalcSubjectId = c.Id ORDER BY Ordinal FOR JSON PATH) AS pr,
                             (SELECT Ordinal, Kind, SourceName, ColumnName, DataType, IsVisible FROM calc.CalcSubjectViewColumn WHERE CalcSubjectId = c.Id ORDER BY Ordinal FOR JSON PATH) AS vc
                        FROM calc.CalcSubject AS c WHERE c.Id = @id FOR JSON PATH, WITHOUT_ARRAY_WRAPPER);
        COMMIT TRANSACTION;

        INSERT INTO @out VALUES (@target, @id,
            CASE WHEN @new = 1 THEN N'Inserted' WHEN @before = @after AND (@note IS NULL OR @shadowOf IS NOT NULL)
                 THEN N'Unchanged' ELSE N'Updated' END, @note);
        INSERT INTO @applied VALUES (@id);
    END

    SELECT @ds = NULL, @ent = NULL, @met = NULL, @id = NULL, @grain = NULL, @unpack = NULL, @shadowOf = NULL, @note = NULL, @why = NULL,
           @shadowProject = NULL, @shadowOfId = NULL, @shadows = 0;
    SET @ord = (SELECT MIN(Ordinal) FROM @s WHERE Ordinal > @ord);
END

-- Вʼюхи rpt.cs_<Code> — після конфігурації (процедура — 17-rpt-datasets.sql).
DECLARE @vid int = (SELECT MIN(Id) FROM @applied);
DECLARE @gen TABLE (CalcSubjectId int NULL, ViewName sysname NOT NULL, Action nvarchar(16) NOT NULL, Message nvarchar(2000) NULL);
WHILE @vid IS NOT NULL
BEGIN
    INSERT INTO @gen EXEC rpt.usp_GenerateCalcSubjectViews @CalcSubjectId = @vid;
    SET @vid = (SELECT MIN(Id) FROM @applied WHERE Id > @vid);
END

UPDATE o SET Message = CASE WHEN o.Message IS NULL THEN g.Msg WHEN g.Msg IS NULL THEN o.Message ELSE CONCAT(o.Message, N'; ', g.Msg) END
  FROM @out AS o
 CROSS APPLY (SELECT STUFF((SELECT N'; ' + CONCAT(x.ViewName, N': ', x.Action, CASE WHEN x.Message IS NULL THEN N'' ELSE CONCAT(N' — ', x.Message) END)
                               FROM @gen AS x WHERE x.CalcSubjectId = o.CalcSubjectId
                               FOR XML PATH(''), TYPE).value(N'.', N'nvarchar(2000)'), 1, 2, N'') AS Msg) AS g
 WHERE o.CalcSubjectId IS NOT NULL;

SELECT Code, CalcSubjectId, Action, Message FROM @out ORDER BY Code;
