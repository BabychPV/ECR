-- tools/calc-streams/apply-streams.sql
-- ✎ calc-pi-2b (integ-calc-pi-2 AC-S): потоки розрахунку з каталогу JSON — ідемпотентно, за кодом потоку.
--
-- Параметр: @Catalog nvarchar(max) — JSON { "streams": [ … ] } (формат — tools/calc-streams/README.md; приклад —
-- tools/calc-streams/example/streams.json). Запускає Apply-CalcStreams.ps1 (або будь-який клієнт із параметром).
--
-- Що робить для кожного потоку:
--   * шукає джерело (ext.DataSource.Code), сутність (ext.SourceEntity.Code у джерелі) і методологію (calc.Methodology.Code;
--     "methodology": null — довідковий потік). Чогось немає — потік ПРОПУСКАЄТЬСЯ (рядок Skipped з причиною), решта йде далі;
--   * MERGE calc.CalcSubject за Code: оновлює налаштування потоку (SourceQuery і SourceProjectId НЕ чіпає — старий шлях
--     і проєкт-джерело лишаються як є), нового — додає з SourceQuery = '';
--   * слоти, правила методології, правила дозволу й колонки вʼюхи — заміна цілком (як збереження з екрана потоку);
--   * звʼязки з проєктами НЕ чіпає (їх веде адміністратор на екрані потоку);
--   * наприкінці — rpt.usp_GenerateCalcSubjectViews для кожного застосованого потоку.
-- Повторний запуск того самого каталогу нічого не змінює (Action = Unchanged).
-- Результат: (Code, CalcSubjectId, Action ∈ Inserted|Updated|Unchanged|Skipped, Message).
SET NOCOUNT ON;
SET XACT_ABORT ON;

DECLARE @out TABLE (Code nvarchar(128) NOT NULL, CalcSubjectId int NULL, Action nvarchar(16) NOT NULL, Message nvarchar(2000) NULL);

DECLARE @s TABLE (
    Ordinal int NOT NULL PRIMARY KEY, Code nvarchar(128) NOT NULL, Name nvarchar(400) NOT NULL,
    DataSource nvarchar(128) NOT NULL, SourceEntity nvarchar(256) NOT NULL, Methodology nvarchar(128) NULL,
    Grain nvarchar(16) NOT NULL, KeyColumns nvarchar(800) NOT NULL, DateColumn nvarchar(256) NULL,
    EventIdColumn nvarchar(256) NOT NULL, ModifiedColumn nvarchar(256) NULL, RangeColumn nvarchar(256) NULL,
    ScheduleCron nvarchar(128) NULL, PermitFormColumn nvarchar(256) NULL, PermitTypeCode nvarchar(128) NULL,
    UnpackKind nvarchar(16) NULL, UnpackColumnPattern nvarchar(256) NULL, UnpackSeparator nvarchar(8) NULL,
    UnpackDropWithoutSeparator bit NULL, UnpackKeySlots nvarchar(400) NULL, IsActive bit NULL, Body nvarchar(max) NOT NULL);

INSERT INTO @s
SELECT CAST(j.[key] AS int), x.Code, COALESCE(x.Name, x.Code), x.DataSource, x.SourceEntity, x.Methodology,
       COALESCE(x.Grain, N'Event'),
       STUFF((SELECT N';' + LTRIM(RTRIM(k.[value]))   -- FOR XML, не STRING_AGG: підлога сервера — 2016 SP1 (D-101)
                FROM OPENJSON(j.[value], N'$.keyColumns') AS k ORDER BY CAST(k.[key] AS int)
                FOR XML PATH(''), TYPE).value(N'.', N'nvarchar(800)'), 1, 1, N''),
       x.DateColumn, x.EventIdColumn, x.ModifiedColumn, x.RangeColumn, x.ScheduleCron, x.PermitFormColumn, x.PermitTypeCode,
       x.UnpackKind, x.UnpackColumnPattern, x.UnpackSeparator, x.UnpackDropWithoutSeparator, x.UnpackKeySlots, x.IsActive, j.[value]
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
        IsActive bit N'$.isActive') AS x;

DECLARE @ord int = (SELECT MIN(Ordinal) FROM @s);
DECLARE @applied TABLE (Id int NOT NULL);

WHILE @ord IS NOT NULL
BEGIN
    DECLARE @code nvarchar(128), @body nvarchar(max), @ds int, @ent int, @met int, @mcode nvarchar(128), @why nvarchar(2000) = NULL,
            @id int, @before nvarchar(max), @after nvarchar(max), @grain tinyint, @unpack tinyint;
    SELECT @code = LTRIM(RTRIM(Code)), @body = Body, @mcode = Methodology FROM @s WHERE Ordinal = @ord;

    SELECT @ds = d.Id FROM ext.DataSource AS d JOIN @s AS s ON s.Ordinal = @ord AND d.Code = s.DataSource;
    SELECT @ent = e.Id FROM ext.SourceEntity AS e JOIN @s AS s ON s.Ordinal = @ord AND e.DataSourceId = @ds AND e.Code = s.SourceEntity;
    SET @met = (SELECT m.Id FROM calc.Methodology AS m WHERE @mcode IS NOT NULL AND m.Code = @mcode);
    SELECT @grain = CASE s.Grain WHEN N'Event' THEN 1 WHEN N'Day' THEN 2 WHEN N'Month' THEN 3 END,
           @unpack = CASE COALESCE(s.UnpackKind, N'None') WHEN N'None' THEN 0 WHEN N'SplitSlots' THEN 1 END
      FROM @s AS s WHERE s.Ordinal = @ord;

    SET @why = CASE
        WHEN @code IS NULL OR @code = N'' THEN N'code is empty'
        WHEN @ds IS NULL THEN N'data source not found'
        WHEN @ent IS NULL THEN N'source entity not found in the data source'
        WHEN @mcode IS NOT NULL AND @met IS NULL THEN CONCAT(N'methodology ', @mcode, N' not found')
        WHEN @mcode IS NULL AND COL_LENGTH(N'calc.CalcSubject', N'MethodologyId') IS NOT NULL
             AND COLUMNPROPERTY(OBJECT_ID(N'calc.CalcSubject'), N'MethodologyId', 'AllowsNull') = 0
             THEN N'reference streams (no methodology) need the CalcSubjectReferenceStreams migration'
        WHEN @grain IS NULL THEN N'grain must be Event, Day or Month'
        WHEN @unpack IS NULL THEN N'unpack.kind must be None or SplitSlots'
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
            ) AS bad ORDER BY o, k);

    IF @why IS NOT NULL
    BEGIN
        INSERT INTO @out VALUES (COALESCE(@code, N''), NULL, N'Skipped', @why);
    END
    ELSE
    BEGIN
        BEGIN TRANSACTION;
        SET @id = (SELECT Id FROM calc.CalcSubject WITH (UPDLOCK, HOLDLOCK) WHERE Code = @code);

        -- Знімок «до» (налаштування + частини) — щоб розрізнити Updated і Unchanged.
        SET @before = (SELECT c.Name, c.DataSourceId, c.SourceEntityId, c.MethodologyId, c.Grain, c.RowKeyColumns, c.DateColumn,
                              c.EventIdColumn, c.ModifiedColumn, c.RangeColumn, c.ScheduleCron, c.PermitFormColumn, c.PermitTypeCode,
                              c.UnpackKind, c.UnpackColumnPattern, c.UnpackSeparator, c.UnpackDropWithoutSeparator, c.UnpackKeySlots,
                              c.IsActive,
                              (SELECT Ordinal, Name, DataType FROM calc.CalcSubjectSlot WHERE CalcSubjectId = c.Id ORDER BY Ordinal FOR JSON PATH) AS sl,
                              (SELECT Ordinal, [Column], Op, Value, MethodologyId FROM calc.CalcSubjectMethodologyRule WHERE CalcSubjectId = c.Id ORDER BY Ordinal FOR JSON PATH) AS mr,
                              (SELECT Ordinal, Op, Value, PermitFlagField FROM calc.CalcSubjectPermitRule WHERE CalcSubjectId = c.Id ORDER BY Ordinal FOR JSON PATH) AS pr,
                              (SELECT Ordinal, Kind, SourceName, ColumnName, DataType, IsVisible FROM calc.CalcSubjectViewColumn WHERE CalcSubjectId = c.Id ORDER BY Ordinal FOR JSON PATH) AS vc
                         FROM calc.CalcSubject AS c WHERE c.Id = @id FOR JSON PATH, WITHOUT_ARRAY_WRAPPER);

        MERGE calc.CalcSubject WITH (HOLDLOCK) AS t
        USING (SELECT * FROM @s WHERE Ordinal = @ord) AS s ON t.Code = @code
        WHEN MATCHED THEN UPDATE SET
            Name = s.Name, DataSourceId = @ds, SourceEntityId = @ent, MethodologyId = @met, Grain = @grain, RowKeyColumns = s.KeyColumns,
            DateColumn = s.DateColumn, EventIdColumn = s.EventIdColumn, ModifiedColumn = s.ModifiedColumn, RangeColumn = s.RangeColumn,
            ScheduleCron = s.ScheduleCron, PermitFormColumn = s.PermitFormColumn, PermitTypeCode = s.PermitTypeCode, UnpackKind = @unpack,
            UnpackColumnPattern = s.UnpackColumnPattern, UnpackSeparator = s.UnpackSeparator,
            UnpackDropWithoutSeparator = COALESCE(s.UnpackDropWithoutSeparator, 0), UnpackKeySlots = s.UnpackKeySlots,
            IsActive = COALESCE(s.IsActive, 1)
        WHEN NOT MATCHED THEN INSERT (
            Code, Name, DataSourceId, SourceQuery, RowKeyColumns, DateColumn, MethodologyId, Grain, SourceProjectId, IsActive,
            EventIdColumn, ModifiedColumn, PermitFormColumn, PermitTypeCode, RangeColumn, ScheduleCron, SourceEntityId,
            UnpackColumnPattern, UnpackDropWithoutSeparator, UnpackKeySlots, UnpackKind, UnpackSeparator)
        VALUES (
            @code, s.Name, @ds, N'', s.KeyColumns, s.DateColumn, @met, @grain, NULL, COALESCE(s.IsActive, 1),
            s.EventIdColumn, s.ModifiedColumn, s.PermitFormColumn, s.PermitTypeCode, s.RangeColumn, s.ScheduleCron, @ent,
            s.UnpackColumnPattern, COALESCE(s.UnpackDropWithoutSeparator, 0), s.UnpackKeySlots, @unpack, s.UnpackSeparator);

        DECLARE @new bit = CASE WHEN @id IS NULL THEN 1 ELSE 0 END;
        SET @id = (SELECT Id FROM calc.CalcSubject WHERE Code = @code);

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

        SET @after = (SELECT c.Name, c.DataSourceId, c.SourceEntityId, c.MethodologyId, c.Grain, c.RowKeyColumns, c.DateColumn,
                             c.EventIdColumn, c.ModifiedColumn, c.RangeColumn, c.ScheduleCron, c.PermitFormColumn, c.PermitTypeCode,
                             c.UnpackKind, c.UnpackColumnPattern, c.UnpackSeparator, c.UnpackDropWithoutSeparator, c.UnpackKeySlots,
                             c.IsActive,
                             (SELECT Ordinal, Name, DataType FROM calc.CalcSubjectSlot WHERE CalcSubjectId = c.Id ORDER BY Ordinal FOR JSON PATH) AS sl,
                             (SELECT Ordinal, [Column], Op, Value, MethodologyId FROM calc.CalcSubjectMethodologyRule WHERE CalcSubjectId = c.Id ORDER BY Ordinal FOR JSON PATH) AS mr,
                             (SELECT Ordinal, Op, Value, PermitFlagField FROM calc.CalcSubjectPermitRule WHERE CalcSubjectId = c.Id ORDER BY Ordinal FOR JSON PATH) AS pr,
                             (SELECT Ordinal, Kind, SourceName, ColumnName, DataType, IsVisible FROM calc.CalcSubjectViewColumn WHERE CalcSubjectId = c.Id ORDER BY Ordinal FOR JSON PATH) AS vc
                        FROM calc.CalcSubject AS c WHERE c.Id = @id FOR JSON PATH, WITHOUT_ARRAY_WRAPPER);
        COMMIT TRANSACTION;

        INSERT INTO @out VALUES (@code, @id,
            CASE WHEN @new = 1 THEN N'Inserted' WHEN @before = @after THEN N'Unchanged' ELSE N'Updated' END, NULL);
        INSERT INTO @applied VALUES (@id);
    END

    SELECT @ds = NULL, @ent = NULL, @met = NULL, @id = NULL, @grain = NULL, @unpack = NULL;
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

UPDATE o SET Message = g.Msg
  FROM @out AS o
 CROSS APPLY (SELECT STUFF((SELECT N'; ' + CONCAT(x.ViewName, N': ', x.Action, CASE WHEN x.Message IS NULL THEN N'' ELSE CONCAT(N' — ', x.Message) END)
                               FROM @gen AS x WHERE x.CalcSubjectId = o.CalcSubjectId
                               FOR XML PATH(''), TYPE).value(N'.', N'nvarchar(2000)'), 1, 2, N'') AS Msg) AS g
 WHERE o.CalcSubjectId IS NOT NULL;

SELECT Code, CalcSubjectId, Action, Message FROM @out ORDER BY Code;
