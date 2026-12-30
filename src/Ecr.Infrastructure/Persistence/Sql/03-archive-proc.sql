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

-- src/Ecr.Infrastructure/Persistence/Sql/03-archive-proc.sql
-- У застосунку немає ані DDL-прав, ані права запису в arc.* (D-66, B01 §6.4).
--
-- ⚠ Тому всі три процедури — `WITH EXECUTE AS OWNER` (той самий механізм D-66,
-- що в 04/05; аудит L10-08). Викликачу (`ArchiveJob` під обліковим записом
-- служби, DBA вручну) потрібне лише `EXECUTE`. Без цього `ALTER TABLE … DROP
-- CONSTRAINT` і динамічний `TRUNCATE … WITH (PARTITIONS)` перевіряються на
-- праві `ALTER` САМОГО викликача: ланцюжок власності DDL і динамічний SQL не
-- покриває, і архівація під службою падала б відмовою в правах
-- (тест `ArchiveLeastPrivilegeTests`).
-- РУЧНИЙ ІНСТРУМЕНТ DBA. Штатний шлях його НЕ ПОТРЕБУЄ (`D-117`).
--
-- ⛔ Зі штатного шляху процедуру прибрано. Зняття і повернення ключів тепер
-- відбувається в ОДНІЙ транзакції всередині `usp_ArchiveYear`, а DDL і
-- `TRUNCATE` у SQL Server транзакційні: стану «`DROP` зафіксовано, `ADD` — ні»
-- не буває. Ризик «схема без обмежень після збою», який я називав раніше,
-- знімає не `CATCH`, а сама транзакція.
--
-- ⚠ Викликати вручну — лише якщо ключів немає з причини, якої транзакція не
-- допускає: наприклад, їх зняли окремою командою під час розслідування.
--
-- ⚠ WITH CHECK, а не NOCHECK: недовірене обмеження оптимізатор ігнорує, і
-- «ключ є» перетворилося б на «ключ намальовано».
--
-- Each key wants Sch-M on its table and on the one it points to, and whoever saves a cell meanwhile stands behind that wait. So a lock is waited for 5
-- seconds at most, twice for a key: shorter than the 15 seconds a cell save waits (`LockWaitGuard.LockTimeoutMs`). There is no second attempt: a person
-- runs this and chooses the moment. Once the locks are there, WITH CHECK reads the whole table and everybody waits for that, limit or not: outside
-- working hours. A key that was given back stays, also when the next one is refused. The limit ends with the procedure.
CREATE OR ALTER PROCEDURE arc.usp_RestoreArchiveConstraints
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON;
    SET LOCK_TIMEOUT 5000;

    DECLARE @key nvarchar(60) = N'FK_TableRow_Instance (doc.TableRow)', @parent nvarchar(60) = N'doc.TableInstance';

    BEGIN TRY
        IF OBJECT_ID(N'doc.FK_TableRow_Instance', N'F') IS NULL
            ALTER TABLE doc.TableRow WITH CHECK
                ADD CONSTRAINT FK_TableRow_Instance FOREIGN KEY (PeriodKey, TableInstanceId)
                REFERENCES doc.TableInstance (PeriodKey, Id);

        SELECT @key = N'FK_CellValue_Row (doc.CellValue)', @parent = N'doc.TableRow';

        IF OBJECT_ID(N'doc.FK_CellValue_Row', N'F') IS NULL
            ALTER TABLE doc.CellValue WITH CHECK
                ADD CONSTRAINT FK_CellValue_Row FOREIGN KEY (PeriodKey, TableRowId)
                REFERENCES doc.TableRow (PeriodKey, Id);
    END TRY
    BEGIN CATCH
        -- 1750 is "see previous errors": the wait for the table the key points to, but also a table without the key it needs. Only the last number is
        -- seen here, so the text names both causes.
        IF ERROR_NUMBER() NOT IN (1205, 1222, 1750)
            THROW;

        DECLARE @busy nvarchar(1000) =
            N'The foreign key ' + @key + N' was not given back'
            + CASE WHEN ERROR_NUMBER() = 1750
                   THEN N'. Either ' + @parent + N' is in use, or it has lost its primary key (PeriodKey, Id).'
                   ELSE N': the tables of the documents are in use.' END
            + N' No data were changed. When nobody works (reports, imports, calculations), start it again: EXEC arc.usp_RestoreArchiveConstraints.'
            + CASE WHEN ERROR_NUMBER() = 1750
                   THEN N' If it stops with this message at such a time too, the primary key is missing: give it back first (sys.key_constraints shows it).'
                   ELSE N'' END;

        THROW 50024, @busy, 1;
    END CATCH;
END;
GO

-- F-11, H04: the live results of archived months that already lie in `arc.CalculationResult` leave `calc.CalculationResult`, in portions.
--
-- The archive is the answer of a month from the moment its mark is there (`arc.CalcSnapshotPeriod`), and no reader looks at the live rows of
-- the documents of such a month. So a stop after any portion leaves full numbers, and the next call takes the rest; with nothing left it
-- changes nothing.
--
-- - A row goes only if the archive holds the identical one (same key, every column, texts by `Latin1_General_BIN2`). One row of a month
--   without it: nothing of that month is removed, the other months are done, then 50019.
-- - Candidates are what step 1 of `usp_ArchiveYear` copies: marked month, row of a document, run of the snapshot. Results of calc subjects,
--   of superseded runs and of months without a mark stay.
-- - 2000 rows in a transaction: above 5000 locks SQL Server locks the whole table (page locks are off), and every recalculation would wait.
-- - One transfer, return or removal at a time (`arc.transfer`). When another session has it, the removal leaves: @Purged is NULL.
-- - @CheckOnly = 1 compares and removes nothing: step 2 of `usp_ArchiveYear` asks before the archive becomes the answer.
--
-- Other processes remember for 30 seconds which months are archived (`ArchivedCalculationSnapshotStore.MarkerLifetime`), so the application
-- calls this a minute after the mark. By hand: also not earlier.
CREATE OR ALTER PROCEDURE arc.usp_PurgeArchivedCalcResults
    @FromPeriodKey int,
    @ToPeriodKey   int,
    @Purged        bigint = NULL OUTPUT,
    @CheckOnly     bit = 0
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @portionSize int = 2000;
    DECLARE @lock int, @k int, @hot bigint, @twins bigint, @last bigint, @deleted bigint = 0, @n int, @bad nvarchar(400) = N'';
    DECLARE @months TABLE (PeriodKey int NOT NULL PRIMARY KEY);
    DECLARE @portion TABLE (Id bigint NOT NULL PRIMARY KEY);

    SET @Purged = NULL;

    IF @CheckOnly = 0
    BEGIN
        EXEC @lock = sp_getapplock @Resource = N'arc.transfer', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0;
        IF @lock < 0
            RETURN;
    END;

    BEGIN TRY
        -- Only months that still have something: a finished month costs one look by the index of the run.
        INSERT INTO @months (PeriodKey)
        SELECT m.PeriodKey
        FROM arc.CalcSnapshotPeriod AS m
        WHERE m.PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey
          AND EXISTS (SELECT 1
                        FROM arc.CalcSnapshotRun AS s
                       INNER LOOP JOIN calc.CalculationResult AS cr WITH (FORCESEEK) ON cr.PeriodKey = s.PeriodKey AND cr.CalculationRunId = s.Id
                       WHERE s.PeriodKey = m.PeriodKey AND cr.DocumentId IS NOT NULL);

        SELECT @k = MIN(PeriodKey) FROM @months;
        WHILE @k IS NOT NULL
        BEGIN
            -- The archive has no key to look a row up by: its copy of the month gets one. The archive of a marked month does not change here.
            DROP TABLE IF EXISTS #arc;
            SELECT a.Id, a.CalculationRunId, a.MethodologyVersionId, a.DocumentId, a.SourceRowKey, a.SubstanceEntryId, a.OutputCode, a.Value,
                   a.UnitId, a.Kind, a.TableInstanceId, a.CalcSubjectId
            INTO #arc
            FROM arc.CalculationResult AS a
            WHERE a.PeriodKey = @k;
            CREATE CLUSTERED INDEX IX_arc ON #arc (Id);

            SELECT @hot = COUNT_BIG(*), @twins = COUNT_BIG(tw.One)
            FROM calc.CalculationResult AS cr
            OUTER APPLY (SELECT TOP (1) 1 AS One
                           FROM #arc AS a
                          WHERE a.Id = cr.Id
                            AND EXISTS (SELECT a.CalculationRunId, a.MethodologyVersionId, a.DocumentId,
                                   a.SourceRowKey COLLATE Latin1_General_BIN2, a.SubstanceEntryId,
                                   a.OutputCode COLLATE Latin1_General_BIN2, a.Value, a.UnitId,
                                   CAST(a.Kind AS int), a.TableInstanceId, a.CalcSubjectId
                            INTERSECT
                            SELECT cr.CalculationRunId, cr.MethodologyVersionId, cr.DocumentId,
                                   cr.SourceRowKey COLLATE Latin1_General_BIN2, cr.SubstanceEntryId,
                                   cr.OutputCode COLLATE Latin1_General_BIN2, cr.Value, cr.UnitId,
                                   CAST(cr.Kind AS int), cr.TableInstanceId, cr.CalcSubjectId)) AS tw
            WHERE cr.PeriodKey = @k AND cr.DocumentId IS NOT NULL
              AND EXISTS (SELECT 1 FROM arc.CalcSnapshotRun AS s WHERE s.PeriodKey = @k AND s.Id = cr.CalculationRunId)
            OPTION (RECOMPILE);

            IF @hot <> @twins
                SET @bad = LEFT(CONCAT(@bad, N' ', @k, N' (', @hot, N'/', @twins, N')'), 400);

            IF @CheckOnly = 0 AND @hot = @twins
            BEGIN
                SET @last = 0;
                WHILE 1 = 1
                BEGIN
                    DELETE FROM @portion;
                    INSERT INTO @portion (Id)
                    SELECT TOP (@portionSize) cr.Id
                    FROM calc.CalculationResult AS cr
                    WHERE cr.PeriodKey = @k AND cr.Id > @last AND cr.DocumentId IS NOT NULL
                      AND EXISTS (SELECT 1 FROM arc.CalcSnapshotRun AS s WHERE s.PeriodKey = @k AND s.Id = cr.CalculationRunId)
                    ORDER BY cr.Id;

                    IF NOT EXISTS (SELECT 1 FROM @portion) BREAK;
                    SELECT @last = MAX(Id) FROM @portion;

                    -- The mark and the twin once more, in the transaction that removes.
                    BEGIN TRAN;
                        DELETE cr
                        FROM @portion AS p
                        INNER LOOP JOIN calc.CalculationResult AS cr ON cr.PeriodKey = @k AND cr.Id = p.Id
                        WHERE EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS m WITH (HOLDLOCK) WHERE m.PeriodKey = @k)
                          AND EXISTS (SELECT 1 FROM #arc AS a
                                       WHERE a.Id = cr.Id
                                         AND EXISTS (SELECT a.CalculationRunId, a.MethodologyVersionId, a.DocumentId,
                                                a.SourceRowKey COLLATE Latin1_General_BIN2, a.SubstanceEntryId,
                                                a.OutputCode COLLATE Latin1_General_BIN2, a.Value, a.UnitId,
                                                CAST(a.Kind AS int), a.TableInstanceId, a.CalcSubjectId
                                         INTERSECT
                                         SELECT cr.CalculationRunId, cr.MethodologyVersionId, cr.DocumentId,
                                                cr.SourceRowKey COLLATE Latin1_General_BIN2, cr.SubstanceEntryId,
                                                cr.OutputCode COLLATE Latin1_General_BIN2, cr.Value, cr.UnitId,
                                                CAST(cr.Kind AS int), cr.TableInstanceId, cr.CalcSubjectId));
                        SET @n = @@ROWCOUNT;
                    COMMIT;

                    SET @deleted = @deleted + @n;
                    IF @n <> (SELECT COUNT(*) FROM @portion)
                    BEGIN
                        SET @bad = LEFT(CONCAT(@bad, N' ', @k), 400);
                        BREAK;
                    END;
                END;
            END;

            SELECT @k = MIN(PeriodKey) FROM @months WHERE PeriodKey > @k;
        END;

        IF @bad <> N''
        BEGIN
            DECLARE @msg nvarchar(1000) =
                N'Live calculation results differ from their archive copy (month, live rows, identical rows):' + @bad
                + N'. The live rows of these months were not removed.';
            THROW 50019, @msg, 1;
        END;
    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK;
        IF @CheckOnly = 0
            EXEC sp_releaseapplock @Resource = N'arc.transfer', @LockOwner = 'Session';
        THROW;
    END CATCH;

    IF @CheckOnly = 0
        EXEC sp_releaseapplock @Resource = N'arc.transfer', @LockOwner = 'Session';

    SET @Purged = @deleted;
END;
GO

-- F329: a year is in the archive or outside of it, never in both places: the views of a year sheet read the months of a row together, and the nightly
-- transfer waits for a person. Called by `usp_ArchiveYear` and `usp_RestoreYear` under their lock, before the journal and before any change. A call
-- that ends such a state (the rest of the year follows, or comes back) passes. Where a month is: the last completed run that covers it, of any
-- project, as in ArchiveReadinessStore.ArchivedPeriodKeysAsync.
CREATE OR ALTER PROCEDURE arc.usp_RefusePartOfYear
    @ProjectId     int,
    @FromPeriodKey int,
    @ToPeriodKey   int,
    @ToArchive     bit
AS
BEGIN
    SET NOCOUNT ON;

    DECLARE @months TABLE (PeriodKey int NOT NULL PRIMARY KEY, IsArchived bit NOT NULL, IsAsked bit NOT NULL);
    INSERT @months (PeriodKey, IsArchived, IsAsked)
    SELECT p.PeriodKey,
           CASE WHEN r.Direction = N'ToArchive' THEN 1 ELSE 0 END,
           CASE WHEN p.PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey THEN 1 ELSE 0 END
      FROM (SELECT DISTINCT d.PeriodKey FROM doc.Period AS d
             WHERE d.PeriodKey BETWEEN @FromPeriodKey / 100 * 100 AND @ToPeriodKey / 100 * 100 + 99) AS p
     OUTER APPLY (SELECT TOP (1) a.Direction FROM itg.ArchiveRun AS a
                   WHERE a.Status = N'Completed' AND a.FromPeriodKey <= p.PeriodKey AND a.ToPeriodKey >= p.PeriodKey
                   ORDER BY a.StartedAt DESC, a.Id DESC) AS r;

    DECLARE @left nvarchar(1000);
    -- Not STRING_AGG: SQL Server 2016 has none.
    SET @left = STUFF((SELECT CONCAT(N', ', m.PeriodKey) FROM @months AS m
                        WHERE m.IsAsked = 0 AND m.IsArchived <> @ToArchive ORDER BY m.PeriodKey FOR XML PATH(N'')), 1, 2, N'');
    IF @left IS NULL RETURN;

    -- The call that keeps the year whole. To the archive: all months outside of it, in one range; when archived months lie between them, the year
    -- comes back first. From the archive: all archived months.
    DECLARE @lo int, @hi int, @back bit = CASE WHEN @ToArchive = 1 THEN 0 ELSE 1 END;
    SELECT @lo = MIN(PeriodKey), @hi = MAX(PeriodKey) FROM @months WHERE IsArchived = @back;
    IF @ToArchive = 1 AND EXISTS (SELECT 1 FROM @months WHERE IsArchived = 1 AND PeriodKey BETWEEN @lo AND @hi)
    BEGIN
        SET @back = 1;
        SELECT @lo = MIN(PeriodKey), @hi = MAX(PeriodKey) FROM @months WHERE IsArchived = 1;
    END;

    DECLARE @msg nvarchar(2000) =
        CONCAT(N'The range ', @FromPeriodKey, N'..', @ToPeriodKey, N' is only a part of the year: ',
               CASE WHEN @ToArchive = 1 THEN N'these months would stay outside of the archive: ' ELSE N'these months would stay in the archive: ' END,
               @left, N'. A year is archived and returned as a whole. Nothing was changed. Run instead: EXEC ',
               CASE WHEN @back = 1 THEN N'arc.usp_RestoreYear' ELSE N'arc.usp_ArchiveYear' END,
               N' @ProjectId = ', @ProjectId, N', @FromPeriodKey = ', @lo, N', @ToPeriodKey = ', @hi,
               CASE WHEN @ToArchive = 1 AND @back = 1 THEN N'; then archive the whole year.' ELSE N';' END);

    THROW 50026, @msg, 1;
END;
GO

CREATE OR ALTER PROCEDURE arc.usp_ArchiveYear
    @ProjectId     int,
    @FromPeriodKey int,
    @ToPeriodKey   int,
    @BatchSize     int = 500000,
    -- H04: 0 - the live results stay and `usp_PurgeArchivedCalcResults` takes them later (the application, a minute after the mark).
    @RemoveResults bit = 1,
    -- F329: 1 is for the tests, which share one database and move one month of it. A half year is no state to work with.
    @PartOfYear    bit = 0
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    -- ⛔ Масштаб сум — 16, як у `doc.CellValue.ValueNumeric` (`D-148`). З 10
    -- знаками звірка не падала б, а ТИХО СЛАБШАЛА: обидві суми однаково
    -- округлилися б, збіг лишився б, і знаки 11–16 перестали б доводити
    -- будь-що.
    --
    -- ⚠ Precision лишається 38 і після переходу стовпця на `decimal(34,16)`,
    -- і ширше вже НЕ БУВАЄ: 38 — максимум SQL Server, і рівно його дає
    -- `SUM(decimal(34,16))` як власний тип результату (перевірено запитом), тож
    -- оголошення точно збігається з тим, що рахується. Формальний запас над
    -- стовпцем справді впав із 10¹⁰ до 10⁴ рядків (22 цілі розряди суми проти
    -- 18 у стовпця), але ДОСЯЖНИЙ запас не змінився: `System.Decimal` несе лише
    -- 29 значущих цифр, тож при масштабі 16 застосунок фізично не може записати
    -- більше за ~7.9·10¹² (13 цілих розрядів) — а це 10⁹ рядків запасу.
    DECLARE @k int, @srcCount bigint, @srcSum decimal(38,16);
    DECLARE @dstCount bigint, @dstSum decimal(38,16);
    DECLARE @p1 int, @p12 int, @range nvarchar(40), @sql nvarchar(600);
    DECLARE @periods int = @ToPeriodKey - @FromPeriodKey + 1;
    DECLARE @lastRow bigint, @lastCol int, @hiRow bigint, @hiCol int;
    DECLARE @lastId bigint, @hiId bigint;
    -- P4 (project-window §10.4): знімок обчислених значень — кількості й сума результатів джерела й архіву.
    DECLARE @snapTaken bit;
    DECLARE @srcRuns bigint, @dstRuns bigint, @srcRes bigint, @dstRes bigint, @srcBind bigint, @dstBind bigint;
    DECLARE @srcResSum decimal(38,16), @dstResSum decimal(38,16);

    -- Пакет менше одного рядка — нескінченний цикл копіювання; NULL — те саме.
    IF @BatchSize IS NULL OR @BatchSize < 1
        THROW 50015, N'@BatchSize має бути додатним числом.', 1;

    ------------------------------------------------------------------------
    -- ЗАПОБІЖНИК 1. Партиція — ПО ПЕРІОДУ, а не по проєкту.
    --
    -- ⛔ `pf_ByPeriodKey` не знає про проєкти: `TRUNCATE ... WITH (PARTITIONS)`
    --    звільняє період ЦІЛКОМ, разом із даними всіх проєктів. Тому
    --    архівувати «рік одного проєкту», поки інший проєкт працює в тих
    --    самих періодах, означає знищити його живі дані.
    --
    -- ⚠ @ProjectId — це проєкт, ЗАРАДИ якого прогін запустили; ФІЗИЧНО
    --    процедура архівує період для всіх. Ця перевірка не дає зачепити
    --    ЖИВИЙ проєкт, а тих, кого зачеплено законно, записує журнал (нижче).
    --    Раніше журнал знав лише про @ProjectId — і різниця між «для одного»
    --    і «для всіх» виявлялася після того, як дані зникли.
    ------------------------------------------------------------------------
    IF EXISTS (
        SELECT 1
        FROM doc.Project AS p
        WHERE p.Status <> 4                                   -- не Archived
          AND EXISTS (SELECT 1 FROM doc.Period AS d
                       WHERE d.ProjectId = p.Id
                         AND d.PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey))
    BEGIN
        DECLARE @blockers nvarchar(400) = STUFF((
            SELECT N', ' + p.Code
            FROM doc.Project AS p
            WHERE p.Status <> 4
              AND EXISTS (SELECT 1 FROM doc.Period AS d
                           WHERE d.ProjectId = p.Id
                             AND d.PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey)
            FOR XML PATH(''), TYPE).value('.', 'nvarchar(400)'), 1, 2, N'');

        DECLARE @msg nvarchar(600) =
            N'Період ' + CAST(@FromPeriodKey AS nvarchar(10)) + N'..' +
            CAST(@ToPeriodKey AS nvarchar(10)) +
            N' використовують незаархівовані проєкти: ' + @blockers +
            N'. Звільнення партиції знищило б їхні дані.';

        THROW 50012, @msg, 1;
    END;

    ------------------------------------------------------------------------
    -- ЗАПОБІЖНИК 2. Межі партицій для цього діапазону мусять існувати.
    --
    -- ⛔ `$PARTITION` для ключа ПОНАД останню межу повертає останню партицію.
    --    Якщо межі на рік не створені, @p1 і @p12 зійдуться в одну — і
    --    `TRUNCATE` зачепив би чужі дані. Це не теорія: саме через цю
    --    властивість `D-108` обмежив Sequence до 12.
    ------------------------------------------------------------------------
    SET @p1  = $PARTITION.pf_ByPeriodKey(@FromPeriodKey);
    SET @p12 = $PARTITION.pf_ByPeriodKey(@ToPeriodKey);

    IF @p12 - @p1 <> @periods - 1
    BEGIN
        DECLARE @bounds nvarchar(400) =
            N'Межі партицій для ' + CAST(@FromPeriodKey AS nvarchar(10)) + N'..' +
            CAST(@ToPeriodKey AS nvarchar(10)) + N' не створені: очікувалося ' +
            CAST(@periods AS nvarchar(10)) + N' партицій, знайдено ' +
            CAST(@p12 - @p1 + 1 AS nvarchar(10)) + N'.';

        THROW 50013, @bounds, 1;
    END;

    ------------------------------------------------------------------------
    -- ЗАПОБІЖНИК 2а (✎ project-window, етап 7, §10.6 п. 2). Діапазон мусить
    -- ТОЧНО збігатися з межами партицій: перша партиція починається рівно з
    -- @FromPeriodKey, а за @ToPeriodKey є межа не пізніше наступного місяця.
    --
    -- ⛔ ЗАПОБІЖНИК 2 рахує лише КІЛЬКІСТЬ партицій. Одноперіодний діапазон
    --    понад останню межу (чи з ключем, якого серед меж немає, як 202613)
    --    дає @p12 - @p1 = 0 = @periods - 1 і проходить, а `TRUNCATE` тоді
    --    звільнив би останню (сусідню) партицію разом із чужими періодами.
    --    Перевірка — до журналу й до будь-якого запису: відмова нічого не
    --    змінює.
    ------------------------------------------------------------------------
    DECLARE @nextAfterTo int =
        CASE WHEN @ToPeriodKey % 100 >= 12 THEN (@ToPeriodKey / 100 + 1) * 100 + 1 ELSE @ToPeriodKey + 1 END;
    DECLARE @upperBound int = (
        SELECT MIN(CAST(rv.value AS int))
        FROM sys.partition_range_values rv
        JOIN sys.partition_functions pf ON pf.function_id = rv.function_id
        WHERE pf.name = N'pf_ByPeriodKey' AND CAST(rv.value AS int) > @ToPeriodKey);

    IF @FromPeriodKey % 100 NOT BETWEEN 1 AND 12
       OR @ToPeriodKey % 100 NOT BETWEEN 1 AND 12
       OR NOT EXISTS (
           SELECT 1
           FROM sys.partition_range_values rv
           JOIN sys.partition_functions pf ON pf.function_id = rv.function_id
           WHERE pf.name = N'pf_ByPeriodKey' AND CAST(rv.value AS int) = @FromPeriodKey)
       OR @upperBound IS NULL
       OR @upperBound > @nextAfterTo
    BEGIN
        DECLARE @exact nvarchar(400) =
            N'Діапазон ' + CAST(@FromPeriodKey AS nvarchar(10)) + N'..' +
            CAST(@ToPeriodKey AS nvarchar(10)) +
            N' не збігається з межами партицій pf_ByPeriodKey (немає межі на початку або після кінця): ' +
            N'TRUNCATE зачепив би сусідні періоди.';

        THROW 50017, @exact, 1;
    END;

    -- Step 2 takes these two keys away and gives them back. ALTER TABLE has one number (3727) for "it waited too long" and for "there is no such
    -- key", so a missing one is told here, before the copy: later it would look like a table in use, for 30 minutes.
    DECLARE @missingKeys nvarchar(200) =
        CASE WHEN OBJECT_ID(N'doc.FK_CellValue_Row', N'F') IS NULL THEN N' FK_CellValue_Row (doc.CellValue)' ELSE N'' END
        + CASE WHEN OBJECT_ID(N'doc.FK_TableRow_Instance', N'F') IS NULL THEN N' FK_TableRow_Instance (doc.TableRow)' ELSE N'' END;

    IF @missingKeys <> N''
    BEGIN
        DECLARE @noKeys nvarchar(600) =
            N'The database has lost a foreign key that the transfer needs:' + @missingKeys
            + N'. Nothing was changed. Run EXEC arc.usp_RestoreArchiveConstraints, then start the transfer again.';

        THROW 50023, @noKeys, 1;
    END;

    -- H04: one transfer, return or removal of results at a time. Of two transfers of one year the second would clear the archive after the first
    -- has emptied the source. The lock belongs to the session, so a crash leaves nothing behind (the journal does: rows `Running`).
    DECLARE @lock int;
    EXEC @lock = sp_getapplock @Resource = N'arc.transfer', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0;
    IF @lock < 0
        THROW 50025, N'Another transfer to the archive, return from it or removal of archived results is running now. Nothing was changed. Start again when it has ended.', 1;

    IF @PartOfYear = 0
    BEGIN
        BEGIN TRY
            EXEC arc.usp_RefusePartOfYear @ProjectId = @ProjectId, @FromPeriodKey = @FromPeriodKey, @ToPeriodKey = @ToPeriodKey, @ToArchive = 1;
        END TRY
        BEGIN CATCH
            EXEC sp_releaseapplock @Resource = N'arc.transfer', @LockOwner = 'Session';
            THROW;
        END CATCH;
    END;

    ------------------------------------------------------------------------
    -- ЖУРНАЛ — на КОЖЕН зачеплений проєкт, а не лише на @ProjectId.
    --
    -- ⛔ Попередня версія записувала один рядок `itg.ArchiveRun` — на
    --    @ProjectId. Фізично ж `TRUNCATE ... WITH (PARTITIONS)` звільняє
    --    період ЦІЛКОМ (див. ЗАПОБІЖНИК 1), тож дані сусіда з тих самих
    --    періодів теж переїжджали в `arc.*`. А `ArchiveAwareCellReader`
    --    вирішує «читати з архіву чи з гарячої схеми» САМЕ за цим журналом:
    --    без свого рядка сусід вважався незаархівованим, читач ішов у
    --    звільнену гарячу партицію і повертав ПОРОЖНЬО. Без помилки, без
    --    попередження — рік просто зникав із звітів.
    --
    -- ⚠ ЗАПОБІЖНИК 1 не закривав цю дірку: він пропускає проєкти зі
    --    `Status = 4`, а «позначений заархівованим» і «фізично перенесений» —
    --    різні стани (позначку ставить людина, перенесення робить ця
    --    процедура після річного грейсу). Проєкт у проміжку між ними для
    --    запобіжника невидимий, а його дані — у тій самій партиції.
    --
    -- ⚠ Обрано саме журналювання, а не звуження `TRUNCATE` до одного
    --    проєкту: звузити його НЕМА ЧИМ. `pf_ByPeriodKey` партиціонує по
    --    `PeriodKey`, і `ProjectId` у `doc.CellValue`/`doc.TableRow` навіть
    --    не колонка — проєкт видно лише через `TableInstance → Document`.
    --    Єдина альтернатива — `DELETE` по проєкту, а це ~108 млн рядків
    --    через журнал транзакцій замість звільнення метаданих.
    ------------------------------------------------------------------------
    DECLARE @Runs TABLE (RunId bigint PRIMARY KEY, ProjectId int NOT NULL);

    INSERT INTO itg.ArchiveRun (ProjectId, Direction, FromPeriodKey, ToPeriodKey, StartedAt, Status)
    OUTPUT inserted.Id, inserted.ProjectId INTO @Runs (RunId, ProjectId)
    VALUES (@ProjectId, N'ToArchive', @FromPeriodKey, @ToPeriodKey, SYSUTCDATETIME(), N'Running');

    -- ⚠ `RowsMoved` у супутніх прогонах лишається нулем НАВМИСНО: рядки
    -- рахуються по партиції, а не по проєкту, і приписати сусідові чуже число
    -- означало б вигадати звітну величину. Що саме сталося — каже примітка.
    INSERT INTO itg.ArchiveRun
        (ProjectId, Direction, FromPeriodKey, ToPeriodKey, StartedAt, Status, ErrorMessage)
    OUTPUT inserted.Id, inserted.ProjectId INTO @Runs (RunId, ProjectId)
    SELECT DISTINCT d.ProjectId, N'ToArchive', @FromPeriodKey, @ToPeriodKey,
           SYSUTCDATETIME(), N'Running',
           N'Спільна партиція: період звільнено прогоном проєкту '
           + CAST(@ProjectId AS nvarchar(10)) + N'.'
    FROM doc.Period AS d
    WHERE d.PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey
      AND d.ProjectId <> @ProjectId;

    -- Позначка «архівується» — теж на всіх: дані сусіда зараз переїжджають
    -- так само, як і свої.
    --
    -- ⚠ B81 (F13 #877): але НЕ на активних (Status = 1). Активний сусід у діапазоні архівації неможливий —
    --    ЗАПОБІЖНИК 1 вище відмовляє (50012) ще до цього рядка, — тож фільтр тут захист у глибину: позначка
    --    «архівується» на активному проєкті хибно показувала б «проєкт архівований» і блокувала правки, поки
    --    триває прогін. Звужувати до одного @ProjectId не можна: дані неактивних сусідів спільної партиції
    --    переїжджають так само, і правка в них посеред переносу загубилася б.
    UPDATE doc.Project SET IsArchiving = 1
     WHERE Id IN (SELECT ProjectId FROM @Runs) AND Status <> 1;

    BEGIN TRY

    ------------------------------------------------------------------------
    -- ЗАПОБІЖНИК 4 (✎ fx-source-delete-followups AC-3, огляд L #1300). Архів НЕ вимагає погодження: проєкт
    -- позначають заархівованим із чернетками (відмовляє лише «подано, не погоджено»). Отже архів — ще один шлях
    -- «заморозити» дані, і він не мусить обходити блокування стирання з кошика джерел:
    -- ⛔ стирання, що вже почалося (`ext.SourceDeletion.State = 2` або блок після початку — `5` з `PurgeStartedAt`),
    --    лишило б в архіві НАПІВСТЕРТИЙ знімок видаленого джерела, а саме стирання — назавжди під блоком «архів».
    --    Відмова тут — ДО будь-якої копії; наступна ніч спробує знову, коли стирання дійде до кінця.
    -- ⚠ Гонку закриває пара: стирання кожною порцією бере `UPDLOCK, HOLDLOCK` на рядки `itg.ArchiveRun` у стані
    --    `Running` (збирач блоків «перенесення в архів іде», `ArchiveTransferRunningProvider`), тож рядок журналу вище
    --    не вставиться, поки порція не закомітиться; після вставки нова порція бачить `Running` і стає під блок. Отже
    --    тут видно кожне стирання, що почалося, а нове вже не почнеться, поки йде цей прогін.
    ------------------------------------------------------------------------
    IF EXISTS (SELECT 1 FROM ext.SourceDeletion
                WHERE State = 2 OR (State = 5 AND PurgeStartedAt IS NOT NULL))
    BEGIN
        DECLARE @purging nvarchar(400) = STUFF((
            SELECT TOP (10) N', ' + d.Code + N' (#' + CAST(d.Id AS nvarchar(10)) + N')'
            FROM ext.SourceDeletion AS d
            WHERE d.State = 2 OR (d.State = 5 AND d.PurgeStartedAt IS NOT NULL)
            ORDER BY d.Id
            FOR XML PATH(''), TYPE).value('.', 'nvarchar(400)'), 1, 2, N'');
        DECLARE @purgingMsg nvarchar(600) =
            N'Архівація ' + CAST(@FromPeriodKey AS nvarchar(10)) + N'..' + CAST(@ToPeriodKey AS nvarchar(10))
            + N' відкладена: іде (або зупинене блоком) стирання з кошика джерел: ' + @purging
            + N'. Архів не бере напівстерті дані; див. runbook §4.5.';
        THROW 50021, @purgingMsg, 1;
    END;

    ------------------------------------------------------------------------
    -- КРОК 1. Копія і звірка. ПОЗА транзакцією: довго і відновлювано.
    --
    -- ⚠ Ідемпотентність ЯВНА: цільові партиції arc.* спершу очищаються. Без
    --    цього повторний запуск після збою кроку 2 подвоїв би архів — і сума
    --    зійшлася б лише випадково.
    ------------------------------------------------------------------------
    SET @range = CAST(@p1 AS nvarchar(10)) + N' TO ' + CAST(@p12 AS nvarchar(10));

    ------------------------------------------------------------------------
    -- ⛔ «Вже заархівовано» — окремий випадок, і без нього ідемпотентність
    --    ЗНИЩУЄ архів. Якщо джерело порожнє, а в архіві рядки є, то рік уже
    --    перенесено: очищення цілі й копіювання з порожнього джерела
    --    залишило б порожній архів, а прогін звітував би про успіх.
    --
    -- ⚠ Знайдено тестом на повторний прогін — саме тим, який я написав, щоб
    --    перевірити ідемпотентність. Різниця між «повторити після збою» і
    --    «повторити після успіху» тут не косметична: у першому випадку
    --    джерело на місці, у другому його вже немає.
    ------------------------------------------------------------------------
    IF NOT EXISTS (SELECT 1 FROM doc.CellValue
                    WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey)
       AND EXISTS (SELECT 1 FROM arc.CellValue
                    WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey)
    BEGIN
        -- F-11: рік, перенесений до прибирання гарячих копій (знімок є, копії лишилися), дочищається тут — та сама
        -- порядкова звірка; розбіжність — 50019, прогін `Failed`, нічого не видалено. Без маркера (архів до P4) — 0.
        IF @RemoveResults = 1
            EXEC arc.usp_PurgeArchivedCalcResults @FromPeriodKey = @FromPeriodKey, @ToPeriodKey = @ToPeriodKey;

        UPDATE itg.ArchiveRun
           SET Status = N'Completed', FinishedAt = SYSUTCDATETIME(),
               LastDonePeriodKey = @ToPeriodKey,
               ErrorMessage = N'Період уже заархівовано: джерело порожнє, архів на місці.'
         WHERE Id IN (SELECT RunId FROM @Runs);

        UPDATE doc.Project SET IsArchiving = 0 WHERE Id IN (SELECT ProjectId FROM @Runs);
        EXEC sp_releaseapplock @Resource = N'arc.transfer', @LockOwner = 'Session';
        RETURN;
    END;

    ------------------------------------------------------------------------
    -- ⛔ U1-01 (аудит 09.10c). Очищення цілі нижче — на ВЕСЬ діапазон, і
    --    безпечне воно лише тоді, коли КОЖЕН рядок `arc.*` діапазону ще має
    --    свій оригінал у `doc.*`: тобто це копія незавершеного попереднього
    --    прогону, яку повтор відтворить з джерела.
    --
    --    Рядок архіву БЕЗ оригіналу — це вже перенесені дані, джерело яких
    --    звільнив `TRUNCATE` попереднього успішного прогону. Так буває, коли
    --    діапазони перекриваються: річний проєкт (202601..202601) архівували
    --    раніше за місячний (202601..202612) у тій самій партиції, або DBA
    --    архівував пів року, а потім рік. Коротке замикання вище цього не
    --    бачить (джерело порожнє не на всьому діапазоні), `DELETE` стирав
    --    архів 202601 без копії, звірка давала 0 = 0, прогін — `Completed`.
    --
    -- ⚠ Перевірка — по КЛЮЧАХ, а не «період порожній у doc.*»: у звільнену
    --    партицію могли лягти нові документи іншого проєкту, і тоді період у
    --    `doc.*` непорожній, а старий архів у ньому все одно без оригіналу.
    --
    -- ⚠ Відмова — ДО будь-якого `DELETE`; `THROW` усередині `TRY` дає
    --    `Failed` у журналі й знімає `IsArchiving` через наявний `CATCH`.
    --    Ціна — анти-з'єднання по архіву діапазону, але лише на гілці, де
    --    `arc.*` діапазону непорожній (повтор або перекриття), не в звичайному
    --    прогоні.
    ------------------------------------------------------------------------
    IF EXISTS (SELECT 1 FROM arc.TableInstance
                WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey)
       OR EXISTS (SELECT 1 FROM arc.TableRow
                   WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey)
       OR EXISTS (SELECT 1 FROM arc.CellValue
                   WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey)
    BEGIN
        DECLARE @archivedOnly nvarchar(400) = STUFF((
            SELECT N', ' + CAST(x.PeriodKey AS nvarchar(10))
            FROM (SELECT a.PeriodKey
                    FROM arc.CellValue AS a
                   WHERE a.PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey
                     AND NOT EXISTS (SELECT 1 FROM doc.CellValue AS d
                                      WHERE d.PeriodKey = a.PeriodKey
                                        AND d.TableRowId = a.TableRowId
                                        AND d.ColumnDefId = a.ColumnDefId)
                  UNION
                  SELECT a.PeriodKey
                    FROM arc.TableRow AS a
                   WHERE a.PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey
                     AND NOT EXISTS (SELECT 1 FROM doc.TableRow AS d
                                      WHERE d.PeriodKey = a.PeriodKey AND d.Id = a.Id)
                  UNION
                  SELECT a.PeriodKey
                    FROM arc.TableInstance AS a
                   WHERE a.PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey
                     AND NOT EXISTS (SELECT 1 FROM doc.TableInstance AS d
                                      WHERE d.PeriodKey = a.PeriodKey AND d.Id = a.Id)) AS x
            ORDER BY x.PeriodKey
            FOR XML PATH(''), TYPE).value('.', 'nvarchar(400)'), 1, 2, N'');

        IF @archivedOnly IS NOT NULL
        BEGIN
            DECLARE @overlapMsg nvarchar(800) =
                N'Діапазон ' + CAST(@FromPeriodKey AS nvarchar(10)) + N'..' +
                CAST(@ToPeriodKey AS nvarchar(10)) +
                N' перекриває вже заархівовані дані без оригіналу в гарячій схемі (періоди: ' +
                @archivedOnly +
                N'). Архів не змінено. Звузьте діапазон до незаархівованих періодів ' +
                N'або спершу поверніть ці періоди (arc.usp_RestoreYear).';

            THROW 50016, @overlapMsg, 1;
        END;
    END;

    -- ⚠ Тут саме DELETE, а не TRUNCATE WITH (PARTITIONS): `arc.*` лежить на
    -- окремій файловій групі колонстором і НЕ партиційована (`02a` §arc,
    -- `D-23`). Партиційний TRUNCATE на ній падає, а TRUNCATE цілої таблиці
    -- знищив би інші роки.
    --
    -- ⚠ Сюди доходить лише архів, КОЖЕН рядок якого має оригінал у `doc.*`
    -- (U1-01 вище), тож `DELETE` на весь діапазон прибирає тільки копії
    -- незавершеного прогону.
    --
    -- ⚠ Виконується лише коли є що прибирати: у звичайному прогоні це
    -- перевірка існування, а не сканування. Ціна платиться лише на повторі
    -- після збою — і саме там вона потрібна, бо без неї архів подвоївся б.
    -- ⚠ Перевіряються ВСІ три таблиці, а не лише `arc.CellValue`: невдалий
    -- прогін міг лягти між вставками і лишити рядки в `arc.TableRow` без
    -- жодної комірки. Перевірка по одній таблиці пропустила б їх, і повторний
    -- прогін подвоїв би саме те, чого не видно в сумах.
    IF EXISTS (SELECT 1 FROM arc.CellValue
                WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey)
       OR EXISTS (SELECT 1 FROM arc.TableRow
                   WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey)
       OR EXISTS (SELECT 1 FROM arc.TableInstance
                   WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey)
       OR EXISTS (SELECT 1 FROM arc.CellPermitPart
                   WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey)
       OR EXISTS (SELECT 1 FROM arc.CellStyle
                   WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey)
       OR EXISTS (SELECT 1 FROM arc.CellFormulaOverride
                   WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey)
    BEGIN
        DELETE FROM arc.CellValue     WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;
        DELETE FROM arc.TableRow      WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;
        DELETE FROM arc.TableInstance WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;
        DELETE FROM arc.CellPermitPart WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;
        DELETE FROM arc.CellStyle      WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;
        DELETE FROM arc.CellFormulaOverride WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;
    END;

    -- P4: знімок незавершеного попереднього прогону — лише в періодах БЕЗ маркера `arc.CalcSnapshotPeriod` (маркер пише
    -- транзакція КРОКУ 2, тож без нього знімок — копія, яку повтор відтворить). ⛔ Знімок періоду З маркером — частина
    -- архіву, і його не чіпає ніщо, крім `usp_RestoreYear`: такий період нижче знімка не переробляє.
    IF EXISTS (SELECT 1 FROM arc.CalculationResult AS x
                WHERE x.PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey
                  AND NOT EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS m WHERE m.PeriodKey = x.PeriodKey))
       OR EXISTS (SELECT 1 FROM arc.CalcSnapshotRun AS x
                   WHERE x.PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey
                     AND NOT EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS m WHERE m.PeriodKey = x.PeriodKey))
       OR EXISTS (SELECT 1 FROM arc.CalcSnapshotBinding AS x
                   WHERE x.PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey
                     AND NOT EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS m WHERE m.PeriodKey = x.PeriodKey))
    BEGIN
        DELETE x FROM arc.CalculationResult AS x
         WHERE x.PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey
           AND NOT EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS m WHERE m.PeriodKey = x.PeriodKey);
        DELETE x FROM arc.CalcSnapshotRun AS x
         WHERE x.PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey
           AND NOT EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS m WHERE m.PeriodKey = x.PeriodKey);
        DELETE x FROM arc.CalcSnapshotBinding AS x
         WHERE x.PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey
           AND NOT EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS m WHERE m.PeriodKey = x.PeriodKey);
    END;

    SET @k = @FromPeriodKey;

    WHILE @k <= @ToPeriodKey
    BEGIN
        SELECT @srcCount = COUNT_BIG(*),
               @srcSum   = ISNULL(SUM(ValueNumeric), 0)
        FROM doc.CellValue WHERE PeriodKey = @k;

        -- Копія — пакетами по @BatchSize рядків (аудит L10-14; розмір дає
        -- `SqlCapabilitiesProbe.ArchiveBatchSize`: 500 тис. на Standard, 2 млн на
        -- Enterprise). Один INSERT на період — одна транзакція на весь період, і
        -- журнал мусить вмістити її цілком; пакети ділять її на автономні шматки.
        -- Звірка нижче йде по ВСЬОМУ періоду, тож обірваний прогін не звітує
        -- успіхом: розбіжність → 50010, повтор починає з очищення arc.* діапазону.
        --
        -- Межі пакета — за ключем (keyset), а не OFFSET: кожен пакет бере
        -- наступні @BatchSize ключів після останнього скопійованого; верхня межа
        -- обчислюється наперед, і INSERT копіює рівно діапазон (last, hi].
        -- TABLOCK → мінімальне логування і прямий запис у columnstore rowgroups
        -- (пакет ≥ 102 400 рядків одразу стає стиснутою групою).
        SELECT @lastRow = NULL, @lastCol = NULL;
        WHILE 1 = 1
        BEGIN
            SELECT @hiRow = NULL, @hiCol = NULL;
            SELECT TOP (1) @hiRow = b.TableRowId, @hiCol = b.ColumnDefId
            FROM (SELECT TOP (@BatchSize) TableRowId, ColumnDefId
                    FROM doc.CellValue
                   WHERE PeriodKey = @k
                     AND (@lastRow IS NULL OR TableRowId > @lastRow
                          OR (TableRowId = @lastRow AND ColumnDefId > @lastCol))
                   ORDER BY TableRowId, ColumnDefId) AS b
            ORDER BY b.TableRowId DESC, b.ColumnDefId DESC
            OPTION (RECOMPILE);

            IF @hiRow IS NULL BREAK;

            INSERT INTO arc.CellValue WITH (TABLOCK)
                (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, ValueNumeric,
                 ValueDate, ValueBool, ValueRegistryEntryId, ValueUnitId, IsCalculated, IsEmpty)
            SELECT PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, ValueNumeric,
                   ValueDate, ValueBool, ValueRegistryEntryId, ValueUnitId, IsCalculated, IsEmpty
            FROM doc.CellValue
            WHERE PeriodKey = @k
              AND (@lastRow IS NULL OR TableRowId > @lastRow
                   OR (TableRowId = @lastRow AND ColumnDefId > @lastCol))
              AND (TableRowId < @hiRow OR (TableRowId = @hiRow AND ColumnDefId <= @hiCol))
            OPTION (RECOMPILE);

            SELECT @lastRow = @hiRow, @lastCol = @hiCol;
        END;

        SET @lastId = NULL;
        WHILE 1 = 1
        BEGIN
            SET @hiId = NULL;
            SELECT @hiId = MAX(b.Id)
            FROM (SELECT TOP (@BatchSize) Id FROM doc.TableRow
                   WHERE PeriodKey = @k AND (@lastId IS NULL OR Id > @lastId)
                   ORDER BY Id) AS b
            OPTION (RECOMPILE);

            IF @hiId IS NULL BREAK;

            INSERT INTO arc.TableRow WITH (TABLOCK)
                (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt)
            SELECT PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, ModifiedAt
            FROM doc.TableRow
            WHERE PeriodKey = @k AND (@lastId IS NULL OR Id > @lastId) AND Id <= @hiId
            OPTION (RECOMPILE);

            SET @lastId = @hiId;
        END;

        SET @lastId = NULL;
        WHILE 1 = 1
        BEGIN
            SET @hiId = NULL;
            SELECT @hiId = MAX(b.Id)
            FROM (SELECT TOP (@BatchSize) Id FROM doc.TableInstance
                   WHERE PeriodKey = @k AND (@lastId IS NULL OR Id > @lastId)
                   ORDER BY Id) AS b
            OPTION (RECOMPILE);

            IF @hiId IS NULL BREAK;

            -- RS: SheetCopyId — інакше відновлення злило б копію аркуша з оригіналом.
            INSERT INTO arc.TableInstance WITH (TABLOCK)
                (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
            SELECT PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId
            FROM doc.TableInstance
            WHERE PeriodKey = @k AND (@lastId IS NULL OR Id > @lastId) AND Id <= @hiId
            OPTION (RECOMPILE);

            SET @lastId = @hiId;
        END;

        -- Feature (j): month parts split between permits — sparse (rows with a mid-month permit change only), one INSERT
        -- per period. Checked at the moment of the TRUNCATE (step 2), like the other tables.
        INSERT INTO arc.CellPermitPart WITH (TABLOCK)
            (PeriodKey, Id, DocumentId, TableDefId, SheetCopyId, RowKey, ColumnDefId, PartNo, RegistryEntryId,
             DayFrom, DayTo, ValueNumeric, MethodologyId, OutputCode, SubstanceEntryId)
        SELECT PeriodKey, Id, DocumentId, TableDefId, SheetCopyId, RowKey, ColumnDefId, PartNo, RegistryEntryId,
               DayFrom, DayTo, ValueNumeric, MethodologyId, OutputCode, SubstanceEntryId
        FROM doc.CellPermitPart
        WHERE PeriodKey = @k;

        -- Debt «ar»: user cell styles and manual formula overrides — sparse like the parts, one INSERT per period;
        -- checked at the moment of the TRUNCATE (step 2) like the other tables.
        INSERT INTO arc.CellStyle WITH (TABLOCK)
            (PeriodKey, TableRowId, ColumnDefId, BackgroundHex, ForegroundHex, IsBold, UpdatedAt, UpdatedByUserId)
        SELECT PeriodKey, TableRowId, ColumnDefId, BackgroundHex, ForegroundHex, IsBold, UpdatedAt, UpdatedByUserId
        FROM doc.CellStyle
        WHERE PeriodKey = @k;

        -- ✎ D-603: + вид джерела ручного значення (формула / PI) і прив'язка.
        INSERT INTO arc.CellFormulaOverride WITH (TABLOCK)
            (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, Reason, SetAt, SetByUserId, SourceKind, BindingId)
        SELECT PeriodKey, TableRowId, ColumnDefId, TableInstanceId, Reason, SetAt, SetByUserId, SourceKind, BindingId
        FROM doc.CellFormulaOverride
        WHERE PeriodKey = @k;

        ----------------------------------------------------------------
        -- P4 (project-window §10.4, §15.2): ЗНІМОК ОБЧИСЛЕНИХ ЗНАЧЕНЬ періоду. `calc.*`/`cfg.*` не переносяться, а
        -- обчислювані колонки звітів беруть їх наживо — без знімка зміна прив'язки після архівації змінювала б архівні
        -- цифри. Копія (джерело не чіпається): прогони `Current` документів проєктів → `arc.CalcSnapshotRun`; їхні
        -- результати → `arc.CalculationResult` (пакетами, як комірки, L10-14); прив'язки таблиць, що мають екземпляри в
        -- періоді, → `arc.CalcSnapshotBinding`. Звірка — та сама 50010 нижче.
        -- ⚠ Період, що вже має маркер (знімок попереднього успішного прогону), не переробляється: знімок — частина архіву.
        ----------------------------------------------------------------
        SET @snapTaken = CASE WHEN EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod WHERE PeriodKey = @k) THEN 1 ELSE 0 END;
        SELECT @srcRuns = 0, @dstRuns = 0, @srcRes = 0, @dstRes = 0, @srcBind = 0, @dstBind = 0,
               @srcResSum = 0, @dstResSum = 0;

        IF @snapTaken = 0
        BEGIN
            SELECT @srcRuns = COUNT_BIG(*)
            FROM calc.CalculationRun
            WHERE PeriodKey = @k AND Status = N'Current' AND ProjectId IS NOT NULL;

            SELECT @srcRes = COUNT_BIG(*), @srcResSum = ISNULL(SUM(cr.Value), 0)
            FROM calc.CalculationResult AS cr
            JOIN calc.CalculationRun AS ru ON ru.Id = cr.CalculationRunId
            WHERE cr.PeriodKey = @k AND cr.DocumentId IS NOT NULL
              AND ru.PeriodKey = @k AND ru.Status = N'Current' AND ru.ProjectId IS NOT NULL;

            SELECT @srcBind = COUNT_BIG(*)
            FROM cfg.CalculationBinding AS b
            WHERE b.TableDefId IN (SELECT ti.TableDefId FROM doc.TableInstance AS ti WHERE ti.PeriodKey = @k);

            INSERT INTO arc.CalcSnapshotRun (PeriodKey, Id, ProjectId, DocumentId, Status)
            SELECT @k, Id, ProjectId, DocumentId, Status
            FROM calc.CalculationRun
            WHERE PeriodKey = @k AND Status = N'Current' AND ProjectId IS NOT NULL;

            -- Результати — keyset за Id (у межах періоду Id унікальний, PK_CalculationResult) і лише прогонів знімка.
            SET @lastId = NULL;
            WHILE 1 = 1
            BEGIN
                SET @hiId = NULL;
                SELECT @hiId = MAX(b.Id)
                FROM (SELECT TOP (@BatchSize) cr.Id
                        FROM calc.CalculationResult AS cr
                       WHERE cr.PeriodKey = @k AND cr.DocumentId IS NOT NULL
                         AND (@lastId IS NULL OR cr.Id > @lastId)
                         AND EXISTS (SELECT 1 FROM arc.CalcSnapshotRun AS s
                                      WHERE s.PeriodKey = @k AND s.Id = cr.CalculationRunId)
                       ORDER BY cr.Id) AS b
                OPTION (RECOMPILE);

                IF @hiId IS NULL BREAK;

                INSERT INTO arc.CalculationResult WITH (TABLOCK)
                    (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, SourceRowKey, SubstanceEntryId,
                     OutputCode, Value, UnitId, Kind, TableInstanceId, CalcSubjectId)
                SELECT cr.PeriodKey, cr.Id, cr.CalculationRunId, cr.MethodologyVersionId, cr.DocumentId, cr.SourceRowKey,
                       cr.SubstanceEntryId, cr.OutputCode, cr.Value, cr.UnitId, cr.Kind, cr.TableInstanceId, cr.CalcSubjectId
                FROM calc.CalculationResult AS cr
                WHERE cr.PeriodKey = @k AND cr.DocumentId IS NOT NULL
                  AND (@lastId IS NULL OR cr.Id > @lastId) AND cr.Id <= @hiId
                  AND EXISTS (SELECT 1 FROM arc.CalcSnapshotRun AS s
                               WHERE s.PeriodKey = @k AND s.Id = cr.CalculationRunId)
                OPTION (RECOMPILE);

                SET @lastId = @hiId;
            END;

            INSERT INTO arc.CalcSnapshotBinding
                (PeriodKey, Id, TableDefId, ColumnDefId, OutputCode, MethodologyId, IsActive, MatchJson)
            SELECT @k, b.Id, b.TableDefId, b.ColumnDefId, b.OutputCode, b.MethodologyId, b.IsActive, b.MatchJson
            FROM cfg.CalculationBinding AS b
            WHERE b.TableDefId IN (SELECT ti.TableDefId FROM doc.TableInstance AS ti WHERE ti.PeriodKey = @k);

            SELECT @dstRuns = COUNT_BIG(*) FROM arc.CalcSnapshotRun WHERE PeriodKey = @k;
            SELECT @dstRes = COUNT_BIG(*), @dstResSum = ISNULL(SUM(Value), 0)
            FROM arc.CalculationResult WHERE PeriodKey = @k;
            SELECT @dstBind = COUNT_BIG(*) FROM arc.CalcSnapshotBinding WHERE PeriodKey = @k;
        END;

        SELECT @dstCount = COUNT_BIG(*),
               @dstSum   = ISNULL(SUM(ValueNumeric), 0)
        FROM arc.CellValue WHERE PeriodKey = @k;

        -- ⛔ Розбіжність → СТОП. ДАНІ З ДЖЕРЕЛА НЕ ВИДАЛЯЮТЬСЯ — це головне
        --    правило процедури, і крок 2 не починається взагалі.
        -- ⚠ P4: знімок обчислених значень звіряється тут же — кількість прогонів, кількість і сума результатів,
        --    кількість прив'язок; розбіжність не дає дійти до маркера (КРОК 2) і повтор починає знімок з нуля.
        IF (@srcCount <> @dstCount OR @srcSum <> @dstSum
            OR @srcRuns <> @dstRuns OR @srcRes <> @dstRes OR @srcResSum <> @dstResSum OR @srcBind <> @dstBind)
        BEGIN
            INSERT INTO aud.ConsistencyIssue (DetectedAt, Severity, RuleCode, EntityType, EntityId, Message)
            VALUES (SYSUTCDATETIME(), 2, N'ARCHIVE_CHECKSUM', N'Period', @k,
                    N'Розбіжність контрольних сум при архівації; дані джерела збережено.');

            UPDATE itg.ArchiveRun
               SET Status = N'Failed', FinishedAt = SYSUTCDATETIME(), LastDonePeriodKey = @k - 1,
                   ErrorMessage = N'Checksum mismatch'
             WHERE Id IN (SELECT RunId FROM @Runs);

            UPDATE doc.Project SET IsArchiving = 0 WHERE Id IN (SELECT ProjectId FROM @Runs);
            THROW 50010, N'Розбіжність контрольних сум при архівації.', 1;
        END;

        UPDATE itg.ArchiveRun
           SET RowsMoved = RowsMoved
                         + CASE WHEN ProjectId = @ProjectId THEN @srcCount ELSE 0 END,
               LastDonePeriodKey = @k
         WHERE Id IN (SELECT RunId FROM @Runs);

        SET @k = @k + 1;
    END;

    ------------------------------------------------------------------------
    -- КРОК 2. Звільнення партицій. ОДНА транзакція, атомарна (`D-117`).
    --
    -- ⛔ DDL і TRUNCATE у SQL Server ТРАНЗАКЦІЙНІ. Не буває стану, у якому
    --    `DROP` зафіксовано, а `ADD` — ні: будь-який збій відкочує і ключі, і
    --    дані. Саме тому `usp_RestoreArchiveConstraints` зі штатного шляху
    --    прибрано — вона не має чого відновлювати.
    --
    -- ⚠ Поки транзакція триває, таблиці під Sch-M-блокуванням: писати в них
    --    фізично неможливо. «Вікно без обмежень» — це вікно, у якому немає що
    --    перевіряти.
    --
    -- ⚠ Порядок звільнення — від ДОЧІРНЬОЇ таблиці до батьківської: комірки,
    --    рядки, екземпляри.
    --
    -- ⚠ `WITH CHECK` сканує doc.CellValue цілком (~108 млн рядків) і тримає
    --    Sch-M: читачі, включно з SSRS, чекають. Вартість заміряти на DEV;
    --    за порогом 30 хв — двофазний варіант із `D-117`.
    ------------------------------------------------------------------------
    -- The locks first, and this procedure is the one that gives way. People go on working in the other years: a save has its row and then
    -- wants its cell, the first opening of a month has the instance and then writes rows, so no order of whole tables fits both. Whoever
    -- asks for a table meanwhile queues behind this wait. So each lock is waited for 1 second at most (six tables, about 6 seconds in an
    -- attempt, shorter than the 15 seconds a cell save waits: `LockWaitGuard.LockTimeoutMs`), and after that or a deadlock everything is
    -- given back, the others go on, and it is tried again after 5 seconds. Nothing is
    -- changed or read before the last lock is there, and the copy of step 1 stays, so a repetition costs nothing. The end is 30 minutes: then
    -- the run is `Failed` as after any other error.
    --
    -- The lock is Sch-M on all six, because TRUNCATE wants it: a reader (row versions, no row lock) passes a TABLOCKX, and TRUNCATE would then
    -- wait for him without a limit. The keys give it on the cells, the rows and the instances. The other three have no key here: they get the
    -- setting of LOCK_ESCALATION that they have already.
    --
    -- A key can also go after the check before the copy. The number 3727 does not tell that from a wait, so each attempt looks first; this look keeps the
    -- limit of a lock too.
    DECLARE @locksUntil datetime2(3) = DATEADD(MINUTE, 30, SYSUTCDATETIME()), @locked bit = 0;

    WHILE @locked = 0
    BEGIN
        BEGIN TRY
            SET DEADLOCK_PRIORITY LOW;
            SET LOCK_TIMEOUT 1000;

            SET @missingKeys =
                CASE WHEN OBJECT_ID(N'doc.FK_CellValue_Row', N'F') IS NULL THEN N' FK_CellValue_Row (doc.CellValue)' ELSE N'' END
                + CASE WHEN OBJECT_ID(N'doc.FK_TableRow_Instance', N'F') IS NULL THEN N' FK_TableRow_Instance (doc.TableRow)' ELSE N'' END;

            IF @missingKeys <> N''
            BEGIN
                SET @noKeys =
                    N'The database has lost a foreign key that the transfer needs:' + @missingKeys
                    + N'. The year was not taken out of the documents. Nothing is lost: the copy in the archive is complete, the year is still read from '
                    + N'the documents. Run EXEC arc.usp_RestoreArchiveConstraints, then start the transfer again.';

                THROW 50023, @noKeys, 1;
            END;

            BEGIN TRAN;

            ALTER TABLE doc.CellValue DROP CONSTRAINT FK_CellValue_Row;
            ALTER TABLE doc.TableRow  DROP CONSTRAINT FK_TableRow_Instance;

            SET @sql = N'';
            SELECT @sql += N'ALTER TABLE doc.' + QUOTENAME(t.name) + N' SET (LOCK_ESCALATION = '
                         + t.lock_escalation_desc COLLATE DATABASE_DEFAULT + N'); '
            FROM sys.tables AS t
            WHERE t.object_id IN (OBJECT_ID(N'doc.CellPermitPart'), OBJECT_ID(N'doc.CellStyle'), OBJECT_ID(N'doc.CellFormulaOverride'));
            EXEC sys.sp_executesql @sql;
            SET @locked = 1;
        END TRY
        BEGIN CATCH
            IF @@TRANCOUNT > 0 ROLLBACK;

            -- The limit is not for what follows, nor for the record of a failure: that one must not end with a lock timeout itself.
            SET LOCK_TIMEOUT -1;
            SET DEADLOCK_PRIORITY NORMAL;

            -- 3727: ALTER TABLE says "see previous errors" when it waited too long; only its last number is seen here.
            IF ERROR_NUMBER() NOT IN (1205, 1222, 3727)
                THROW;

            IF SYSUTCDATETIME() > @locksUntil
                THROW 50022, N'The tables of the documents were in use for 30 minutes, so the year was not taken out of them. Nothing is lost: the copy in the archive is complete, the year is still read from the documents. Start the transfer again when less is going on (reports, imports, calculations).', 1;

            WAITFOR DELAY '00:00:05';
        END CATCH;
    END;

    SET LOCK_TIMEOUT -1;
    SET DEADLOCK_PRIORITY NORMAL;

        --------------------------------------------------------------------
        -- ЗАПОБІЖНИК 3. Повторна звірка В МОМЕНТ знищення.
        --
        -- ⛔ Суми з кроку 1 знімалися по одній партиції за раз і до кінця
        --    прогону встигали застаріти на години. Усе, що лягло в гарячу
        --    схему в цьому проміжку, `TRUNCATE` знищував — а прогін звітував
        --    `Completed`, бо звіряв стан, якого вже не існувало. Контрольна
        --    сума, знята задовго до видалення, не доводить нічого про те, що
        --    видаляють.
        --
        -- ⚠ Проміжок закритий не «уважнішим кроком 1», а МІСЦЕМ перевірки:
        --    вона стоїть ПІСЛЯ `ALTER TABLE ... DROP CONSTRAINT`, тобто коли
        --    транзакція вже тримає Sch-M на `doc.CellValue` і `doc.TableRow`.
        --    Під Sch-M писати в них фізично неможливо, тож між цим `SELECT` і
        --    `TRUNCATE` нового рядка з'явитися не може.
        --
        -- ⚠ `TABLOCKX` — не перестраховка. База працює під RCSI (`06`), де
        --    читач за замовчуванням бачить ЗНІМОК і не блокує писача; на
        --    `doc.TableInstance` Sch-M на цей момент ще немає, і без явного
        --    блокування перевірка звіряла б застарілий знімок.
        --
        -- ⚠ Звіряється з `arc.*`, а не з числами кроку 1: архів — це те, що
        --    ЗАЛИШИТЬСЯ, і питання стоїть саме так — «чи все, що зараз у
        --    джерелі, вже лежить в архіві».
        --------------------------------------------------------------------
        DECLARE @gapSrcCells bigint, @gapDstCells bigint;
        DECLARE @gapSrcSum decimal(38,16), @gapDstSum decimal(38,16);
        DECLARE @gapSrcRows bigint, @gapDstRows bigint;
        DECLARE @gapSrcInst bigint, @gapDstInst bigint;
        -- ⛔ R-6 / D-23 (аудит 2026-11): третя сума — ВМІСТ (рядки, дати, Id довідника, прапори), а не лише кількість
        --    і числова сума. Доти зміна ValueString/ValueDate/ValueRegistryEntryId/ValueBool або прапора рядка
        --    (IsOrphaned від нічного сканера) між копією і TRUNCATE не міняла ні кількості, ні суми, і TRUNCATE її нищив.
        --    Переліки колонок у doc.* і arc.* ОДНАКОВІ, типи теж (12-archive-tables.sql), тож суми порівнювані.
        DECLARE @gapSrcChk int, @gapDstChk int, @gapSrcRowChk int, @gapDstRowChk int;

        SELECT @gapSrcCells = COUNT_BIG(*), @gapSrcSum = ISNULL(SUM(ValueNumeric), 0),
               @gapSrcChk = CHECKSUM_AGG(BINARY_CHECKSUM(TableRowId, ColumnDefId, TableDefId, ValueString, ValueNumeric, ValueDate,
                                                         ValueBool, ValueRegistryEntryId, ValueUnitId, IsCalculated, IsEmpty))
        FROM doc.CellValue WITH (TABLOCKX)
        WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;

        SELECT @gapSrcRows = COUNT_BIG(*),
               @gapSrcRowChk = CHECKSUM_AGG(BINARY_CHECKSUM(Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned))
        FROM doc.TableRow WITH (TABLOCKX)
        WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;

        SELECT @gapSrcInst = COUNT_BIG(*)
        FROM doc.TableInstance WITH (TABLOCKX)
        WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;

        SELECT @gapDstCells = COUNT_BIG(*), @gapDstSum = ISNULL(SUM(ValueNumeric), 0),
               @gapDstChk = CHECKSUM_AGG(BINARY_CHECKSUM(TableRowId, ColumnDefId, TableDefId, ValueString, ValueNumeric, ValueDate,
                                                         ValueBool, ValueRegistryEntryId, ValueUnitId, IsCalculated, IsEmpty))
        FROM arc.CellValue
        WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;

        SELECT @gapDstRows = COUNT_BIG(*),
               @gapDstRowChk = CHECKSUM_AGG(BINARY_CHECKSUM(Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned))
        FROM arc.TableRow
        WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;

        SELECT @gapDstInst = COUNT_BIG(*)
        FROM arc.TableInstance
        WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;

        -- Feature (j): parts — the same «everything in the source is in the archive» check, under TABLOCKX.
        DECLARE @gapSrcParts bigint, @gapDstParts bigint;
        SELECT @gapSrcParts = COUNT_BIG(*)
        FROM doc.CellPermitPart WITH (TABLOCKX)
        WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;
        SELECT @gapDstParts = COUNT_BIG(*)
        FROM arc.CellPermitPart
        WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;

        -- Debt «ar»: styles and overrides — the same check, under TABLOCKX.
        DECLARE @gapSrcStyles bigint, @gapDstStyles bigint, @gapSrcOverrides bigint, @gapDstOverrides bigint;
        SELECT @gapSrcStyles = COUNT_BIG(*)
        FROM doc.CellStyle WITH (TABLOCKX)
        WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;
        SELECT @gapDstStyles = COUNT_BIG(*)
        FROM arc.CellStyle
        WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;
        SELECT @gapSrcOverrides = COUNT_BIG(*)
        FROM doc.CellFormulaOverride WITH (TABLOCKX)
        WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;
        SELECT @gapDstOverrides = COUNT_BIG(*)
        FROM arc.CellFormulaOverride
        WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;

        IF @gapSrcCells <> @gapDstCells OR @gapSrcSum <> @gapDstSum
           OR @gapSrcRows <> @gapDstRows OR @gapSrcInst <> @gapDstInst
           OR ISNULL(@gapSrcChk, 0) <> ISNULL(@gapDstChk, 0) OR ISNULL(@gapSrcRowChk, 0) <> ISNULL(@gapDstRowChk, 0)
           OR @gapSrcParts <> @gapDstParts
           OR @gapSrcStyles <> @gapDstStyles OR @gapSrcOverrides <> @gapDstOverrides
        BEGIN
            -- ⛔ `THROW` усередині транзакції: `XACT_ABORT` відкочує і зняття
            --    ключів, і — головне — не дає дійти до `TRUNCATE`. Джерело
            --    лишається цілим, повторний прогін перенесе його разом із
            --    тим, що додалося (крок 1 ідемпотентний).
            DECLARE @gapMsg nvarchar(600) =
                N'Джерело змінилося після звірки сум: комірок '
                + CAST(@gapSrcCells AS nvarchar(20)) + N' проти '
                + CAST(@gapDstCells AS nvarchar(20)) + N' в архіві, рядків '
                + CAST(@gapSrcRows AS nvarchar(20)) + N' проти '
                + CAST(@gapDstRows AS nvarchar(20))
                + N'. Партиції не звільнено.';

            THROW 50014, @gapMsg, 1;
        END;

        SET @sql = N'TRUNCATE TABLE doc.CellValue     WITH (PARTITIONS (' + @range + N'));';
        EXEC sp_executesql @sql;
        SET @sql = N'TRUNCATE TABLE doc.TableRow      WITH (PARTITIONS (' + @range + N'));';
        EXEC sp_executesql @sql;
        SET @sql = N'TRUNCATE TABLE doc.TableInstance WITH (PARTITIONS (' + @range + N'));';
        EXEC sp_executesql @sql;
        SET @sql = N'TRUNCATE TABLE doc.CellPermitPart WITH (PARTITIONS (' + @range + N'));';
        EXEC sp_executesql @sql;
        SET @sql = N'TRUNCATE TABLE doc.CellStyle WITH (PARTITIONS (' + @range + N'));';
        EXEC sp_executesql @sql;
        SET @sql = N'TRUNCATE TABLE doc.CellFormulaOverride WITH (PARTITIONS (' + @range + N'));';
        EXEC sp_executesql @sql;

        ALTER TABLE doc.TableRow WITH CHECK
            ADD CONSTRAINT FK_TableRow_Instance FOREIGN KEY (PeriodKey, TableInstanceId)
            REFERENCES doc.TableInstance (PeriodKey, Id);

        ALTER TABLE doc.CellValue WITH CHECK
            ADD CONSTRAINT FK_CellValue_Row FOREIGN KEY (PeriodKey, TableRowId)
            REFERENCES doc.TableRow (PeriodKey, Id);

        -- P4: маркер знімка обчислених значень — у ТІЙ САМІЙ транзакції, що звільнення партицій: або дані перенесено
        -- і `arc.v_Calc*Eff` читають знімок, або (відкат) нічого не сталося і період читається наживо. Лише місяці
        -- діапазону (1–12) без маркера; період із маркером зберігає свій первинний знімок.
        INSERT INTO arc.CalcSnapshotPeriod (PeriodKey, ArchiveRunId, TakenAt)
        SELECT k.p, (SELECT MIN(RunId) FROM @Runs WHERE ProjectId = @ProjectId), SYSUTCDATETIME()
        FROM (SELECT TOP (@periods) @FromPeriodKey - 1 + ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS p
                FROM sys.all_objects) AS k
        WHERE k.p % 100 BETWEEN 1 AND 12
          AND NOT EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS m WHERE m.PeriodKey = k.p);

        -- H04: from this commit on the archive is the answer, so it has to hold what is live now: the current runs of each month marked here and
        -- as many results as they have, and for every live row the identical one. Otherwise 50019: all of step 2 is undone, the run is `Failed`.
        -- The current runs are locked until the commit, last of all and only by project and month: with HOLDLOCK also the places in
        -- UX_CalculationRun_Current where a first one would go. So no run becomes current between this check and the mark. What comes after the
        -- commit comes after the archiving: the archive does not change any more.
        DECLARE @firstRun bigint = (SELECT MIN(RunId) FROM @Runs WHERE ProjectId = @ProjectId);

        EXEC arc.usp_PurgeArchivedCalcResults @FromPeriodKey = @FromPeriodKey, @ToPeriodKey = @ToPeriodKey, @CheckOnly = 1;

        -- The rows are counted (and compared above) before the lock: the range it takes can reach the first month of the next project, whose
        -- calculation must not wait for the reading of a year. The results of a finished run do not change, only a new run brings others.
        IF (SELECT COUNT_BIG(*)
              FROM arc.CalculationResult AS a
              JOIN arc.CalcSnapshotPeriod AS m ON m.PeriodKey = a.PeriodKey AND m.ArchiveRunId = @firstRun
             WHERE a.PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey)
           <> (SELECT COUNT_BIG(*)
                 FROM calc.CalculationResult AS cr
                 JOIN arc.CalcSnapshotRun AS s ON s.PeriodKey = cr.PeriodKey AND s.Id = cr.CalculationRunId
                 JOIN arc.CalcSnapshotPeriod AS m ON m.PeriodKey = cr.PeriodKey AND m.ArchiveRunId = @firstRun
                WHERE cr.PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey AND cr.DocumentId IS NOT NULL)
            THROW 50019, N'The calculation results changed after they were copied to the archive. Nothing was taken out of the documents. Start the transfer again.', 1;

        IF EXISTS (SELECT 1
                     FROM arc.CalcSnapshotPeriod AS m
                    CROSS JOIN doc.Project AS p
                    INNER LOOP JOIN calc.CalculationRun AS r WITH (HOLDLOCK, FORCESEEK (UX_CalculationRun_Current (ProjectId, PeriodKey)))
                       ON r.ProjectId = p.Id AND r.PeriodKey = m.PeriodKey AND r.Status = N'Current'
                    WHERE m.PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey AND m.ArchiveRunId = @firstRun
                      AND NOT EXISTS (SELECT 1 FROM arc.CalcSnapshotRun AS s WHERE s.PeriodKey = m.PeriodKey AND s.Id = r.Id))
           OR EXISTS (SELECT s.PeriodKey, s.Id
                        FROM arc.CalcSnapshotRun AS s
                        JOIN arc.CalcSnapshotPeriod AS m ON m.PeriodKey = s.PeriodKey AND m.ArchiveRunId = @firstRun
                       WHERE s.PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey
                         AND NOT EXISTS (SELECT 1 FROM calc.CalculationRun AS r WITH (HOLDLOCK, FORCESEEK) WHERE r.Id = s.Id AND r.Status = N'Current'))
            THROW 50019, N'The calculation results changed after they were copied to the archive. Nothing was taken out of the documents. Start the transfer again.', 1;

        -- In the same commit as the data: readers of cells take the side that the last `Completed` run names. A stop between the two would leave
        -- them in the emptied tables. The mark gets the time of now, not of before the comparison (minutes in a big year): the removal counts from it.
        DECLARE @done datetime2(3) = SYSUTCDATETIME();
        UPDATE arc.CalcSnapshotPeriod SET TakenAt = @done WHERE ArchiveRunId = @firstRun;
        UPDATE itg.ArchiveRun SET Status = N'Completed', FinishedAt = @done WHERE Id IN (SELECT RunId FROM @Runs);
        UPDATE doc.Project SET IsArchiving = 0 WHERE Id IN (SELECT ProjectId FROM @Runs);

    COMMIT;

    END TRY
    BEGIN CATCH
        -- ⚠ Відкат робить XACT_ABORT; тут лишається тільки зняти позначку і
        -- підняти помилку далі. Ключі й дані повернула транзакція.
        IF @@TRANCOUNT > 0 ROLLBACK;

        -- ⚠ Запис у журнал знахідок — ПІСЛЯ відкату: усередині транзакції він
        -- відкотився б разом із нею, і найдорожчий випадок (дані змінилися
        -- під операцією) не лишив би жодного сліду.
        IF ERROR_NUMBER() = 50014
            INSERT INTO aud.ConsistencyIssue
                (DetectedAt, Severity, RuleCode, EntityType, EntityId, Message)
            VALUES (SYSUTCDATETIME(), 2, N'ARCHIVE_GAP', N'Period', @FromPeriodKey,
                    N'Джерело змінилося між звіркою сум і звільненням партиції; '
                    + N'дані джерела збережено.');

        -- F-11: гарячі результати розрахунку не збіглися зі знімком — той самий клас знахідки, що й 50014.
        IF ERROR_NUMBER() = 50019
            INSERT INTO aud.ConsistencyIssue
                (DetectedAt, Severity, RuleCode, EntityType, EntityId, Message)
            VALUES (SYSUTCDATETIME(), 2, N'ARCHIVE_GAP', N'Period', @FromPeriodKey,
                    N'Гарячі результати розрахунку не збіглися зі знімком arc.CalculationResult; '
                    + N'дані джерела збережено.');

        UPDATE itg.ArchiveRun
           SET Status = N'Failed', FinishedAt = SYSUTCDATETIME(), ErrorMessage = ERROR_MESSAGE()
         WHERE Id IN (SELECT RunId FROM @Runs);

        UPDATE doc.Project SET IsArchiving = 0 WHERE Id IN (SELECT ProjectId FROM @Runs);
        EXEC sp_releaseapplock @Resource = N'arc.transfer', @LockOwner = 'Session';
        THROW;
    END CATCH;

    ------------------------------------------------------------------------
    -- B70. ЕТАЛОН АРХІВУ — відбиток кожного періоду діапазону в момент архівації.
    --
    -- ⛔ Слово людини: «заархівовані дані не мають змінюватися; від адміна SQL ніщо не захищає». Застосунок архів не
    --    пише (B69), але пряма правка `arc.*` у SQL доти лишалася непоміченою: нічна перевірка звіряла лише суми
    --    журналу, яких процедура навіть не записувала. Тепер `ConsistencyCheckJob` перераховує той самий відбиток
    --    (`arc.ArchiveRowHash`, 12) і порівнює з цим еталоном — знахідка `ARCHIVE_CHECKSUM`, сутність `arc.Period`.
    --
    -- ⚠ Еталон — у ТИХ САМИХ колонках `itg.ArchiveRun.ChecksumSourceJson`/`ChecksumTargetJson` (жодної міграції), і
    --    в обох однаковий: наявне правило «суми джерела й цілі різні» (сутність `itg.ArchiveRun`) мовчить, а затерте
    --    одне з двох — уже знахідка того правила. Запис для КОЖНОГО періоду діапазону, порожній теж (c = 0): «запису
    --    про період немає» означає «еталона немає», а не «період був порожній».
    --
    -- ⚠ Після `COMMIT`, а не в транзакції кроку 2: там Sch-M на гарячих таблицях, і повторне читання архіву лише
    --    подовжило б вікно блокування. Архів тут уже остаточний — пише в нього лише ця процедура.
    --
    -- ⛔ Збій обчислення НЕ робить прогін `Failed`: дані вже перенесено, а `ArchiveAwareCellReader` вирішує «читати з
    --    архіву» саме за `Completed` — позначка збою сховала б рік від читачів. Еталон лишається NULL, нічна перевірка
    --    запише його сама (`baseline`) і скаже про це в підсумку прогону; причина — у `ErrorMessage`.
    ------------------------------------------------------------------------
    DECLARE @fingerprint nvarchar(max), @fingerprintError nvarchar(400);

    BEGIN TRY
        WITH k AS (
            SELECT TOP (@periods) @FromPeriodKey - 1 + ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS p
              FROM sys.all_objects),
        agg AS (
            SELECT h.PeriodKey, h.Kind, COUNT_BIG(*) AS n, SUM(CAST(h.RowHash AS decimal(38,0))) AS s
              FROM arc.ArchiveRowHash AS h
             WHERE h.PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey
             GROUP BY h.PeriodKey, h.Kind)
        SELECT @fingerprint = (
            SELECT 1 AS v, N'archive' AS origin,
                   (SELECT k.p,
                           ISNULL(c.n, 0) AS c, ISNULL(CONVERT(varchar(40), c.s), '0') AS ch,
                           ISNULL(r.n, 0) AS r, ISNULL(CONVERT(varchar(40), r.s), '0') AS rh,
                           ISNULL(i.n, 0) AS i, ISNULL(CONVERT(varchar(40), i.s), '0') AS ih,
                           -- B87: частини місяця між дозволами (pp), стилі (s), ручні перевизначення формул (o).
                           -- ⚠ Пишуться ЗАВЖДИ (порожні — 0): еталон без цих полів — це архів до B87, і перевірка
                           --    звіряє його лише за c/r/i (`ArchiveTamperCheck`), а не вважає зміненим.
                           ISNULL(pp.n, 0) AS pp, ISNULL(CONVERT(varchar(40), pp.s), '0') AS pph,
                           ISNULL(st.n, 0) AS s, ISNULL(CONVERT(varchar(40), st.s), '0') AS sh,
                           ISNULL(fo.n, 0) AS o, ISNULL(CONVERT(varchar(40), fo.s), '0') AS oh,
                           -- P4: знімок обчислених значень — результати (cr), прогони (sr), прив'язки (sb), маркер (sm).
                           -- ⚠ Той самий прийом, що B87: еталон без цих полів (архів до P4) звіряється без них.
                           ISNULL(cr.n, 0) AS cr, ISNULL(CONVERT(varchar(40), cr.s), '0') AS crh,
                           ISNULL(sr.n, 0) AS sr, ISNULL(CONVERT(varchar(40), sr.s), '0') AS srh,
                           ISNULL(sb.n, 0) AS sb, ISNULL(CONVERT(varchar(40), sb.s), '0') AS sbh,
                           ISNULL(sm.n, 0) AS sm, ISNULL(CONVERT(varchar(40), sm.s), '0') AS smh,
                           -- ✎ D-603: вид джерела ручних значень і прив'язка (os); еталон без них звіряється без них.
                           ISNULL(os.n, 0) AS os, ISNULL(CONVERT(varchar(40), os.s), '0') AS osh,
                           -- F200: the results the parts divide (pn); a reference without them is compared without them.
                           ISNULL(pn.n, 0) AS pn, ISNULL(CONVERT(varchar(40), pn.s), '0') AS pnh
                      FROM k
                      LEFT JOIN agg AS c ON c.PeriodKey = k.p AND c.Kind = 1
                      LEFT JOIN agg AS r ON r.PeriodKey = k.p AND r.Kind = 2
                      LEFT JOIN agg AS i ON i.PeriodKey = k.p AND i.Kind = 3
                      LEFT JOIN agg AS pp ON pp.PeriodKey = k.p AND pp.Kind = 4
                      LEFT JOIN agg AS st ON st.PeriodKey = k.p AND st.Kind = 5
                      LEFT JOIN agg AS fo ON fo.PeriodKey = k.p AND fo.Kind = 6
                      LEFT JOIN agg AS cr ON cr.PeriodKey = k.p AND cr.Kind = 7
                      LEFT JOIN agg AS sr ON sr.PeriodKey = k.p AND sr.Kind = 8
                      LEFT JOIN agg AS sb ON sb.PeriodKey = k.p AND sb.Kind = 9
                      LEFT JOIN agg AS sm ON sm.PeriodKey = k.p AND sm.Kind = 10
                      LEFT JOIN agg AS os ON os.PeriodKey = k.p AND os.Kind = 11
                      LEFT JOIN agg AS pn ON pn.PeriodKey = k.p AND pn.Kind = 12
                     ORDER BY k.p
                     FOR JSON PATH) AS periods
            FOR JSON PATH, WITHOUT_ARRAY_WRAPPER);
    END TRY
    BEGIN CATCH
        SELECT @fingerprint = NULL,
               @fingerprintError = N'Еталон архіву (B70) не записано: ' + LEFT(ERROR_MESSAGE(), 300)
                                 + N'. Нічна перевірка узгодженості запише його сама.';
    END CATCH;

    UPDATE itg.ArchiveRun
       SET ChecksumSourceJson = @fingerprint, ChecksumTargetJson = @fingerprint,
           ErrorMessage = CASE WHEN @fingerprintError IS NULL THEN ErrorMessage
                               ELSE LEFT(ISNULL(ErrorMessage + N' | ', N'') + @fingerprintError, 2000) END
     WHERE Id IN (SELECT RunId FROM @Runs);

    -- H04: the live copies, in transactions of their own. The year is in the archive already, so a failure here does not make the run `Failed`:
    -- the rest is taken by the next call.
    IF @RemoveResults = 1
    BEGIN
        BEGIN TRY
            EXEC arc.usp_PurgeArchivedCalcResults @FromPeriodKey = @FromPeriodKey, @ToPeriodKey = @ToPeriodKey;
        END TRY
        BEGIN CATCH
            IF @@TRANCOUNT > 0 ROLLBACK;
            INSERT INTO aud.ConsistencyIssue (DetectedAt, Severity, RuleCode, EntityType, EntityId, Message)
            VALUES (SYSUTCDATETIME(), 2, N'ARCHIVE_GAP', N'Period', @FromPeriodKey,
                    LEFT(N'The year is in the archive, but not all live copies of its calculation results were removed: ' + ERROR_MESSAGE(), 2000));
        END CATCH;
    END;

    EXEC sp_releaseapplock @Resource = N'arc.transfer', @LockOwner = 'Session';
END;
GO

-- Розархівація: зворотний напрям тієї самої процедури.
--
-- ⚠ Потрібна не «про всяк випадок»: перерахунок закритого року з окремим
-- погодженням (ФВ-9.7) читає дані звідти, де вони лежать, і рахувати по
-- columnstore-архіву з тими самими бюджетами неможливо. Тому рік повертають
-- у гарячу схему, рахують і архівують знову.
--
-- ⛔ Те саме головне правило: дані з АРХІВУ не видаляються, поки суми не
-- збіглися. Розархівація, що втратила рядок, гірша за архівацію, що його не
-- перенесла: там оригінал на місці, тут його вже немає.
CREATE OR ALTER PROCEDURE arc.usp_RestoreYear
    @ProjectId     int,
    @FromPeriodKey int,
    @ToPeriodKey   int,
    @BatchSize     int = 500000,
    @PartOfYear    bit = 0  -- F329: 1 is for the tests, see `usp_ArchiveYear`
WITH EXECUTE AS OWNER
AS
BEGIN
    SET NOCOUNT ON;
    SET XACT_ABORT ON;

    DECLARE @k int, @moved bigint = 0;
    DECLARE @srcCells bigint, @srcSum decimal(38,16), @srcRows bigint, @srcInst bigint;
    DECLARE @dstCells bigint, @dstSum decimal(38,16), @dstRows bigint, @dstInst bigint;
    DECLARE @srcStyles bigint, @dstStyles bigint, @srcOverrides bigint, @dstOverrides bigint;
    DECLARE @srcParts bigint, @dstParts bigint;  -- D-12
    DECLARE @srcRes bigint, @dstRes bigint;      -- F-11
    DECLARE @lastRow bigint, @lastCol int, @hiRow bigint, @hiCol int;
    DECLARE @lastId bigint, @hiId bigint;

    -- Той самий запобіжник, що в `usp_ArchiveYear`: пакет менше рядка —
    -- нескінченний цикл копіювання. До журналу: нічого не змінено.
    IF @BatchSize IS NULL OR @BatchSize < 1
        THROW 50015, N'@BatchSize має бути додатним числом.', 1;

    -- H04: one transfer, return or removal of results at a time. See `usp_ArchiveYear`. The lock belongs to the session, so a crash leaves nothing behind (the journal does: rows `Running`).
    DECLARE @lock int;
    EXEC @lock = sp_getapplock @Resource = N'arc.transfer', @LockMode = 'Exclusive', @LockOwner = 'Session', @LockTimeout = 0;
    IF @lock < 0
        THROW 50025, N'Another transfer to the archive, return from it or removal of archived results is running now. Nothing was changed. Start again when it has ended.', 1;

    IF @PartOfYear = 0
    BEGIN
        BEGIN TRY
            EXEC arc.usp_RefusePartOfYear @ProjectId = @ProjectId, @FromPeriodKey = @FromPeriodKey, @ToPeriodKey = @ToPeriodKey, @ToArchive = 0;
        END TRY
        BEGIN CATCH
            EXEC sp_releaseapplock @Resource = N'arc.transfer', @LockOwner = 'Session';
            THROW;
        END CATCH;
    END;

    ------------------------------------------------------------------------
    -- ЖУРНАЛ — на КОЖЕН проєкт, чиї дані повертаються, а не лише на @ProjectId.
    --
    -- ⛔ Партиція йде по періоду, а не по проєкту (див. ЗАПОБІЖНИК 1 у
    --    `usp_ArchiveYear`), і повертається так само ЦІЛКОМ. Попередня версія
    --    писала `FromArchive` лише для @ProjectId: у сусіда останнім
    --    завершеним прогоном лишався `ToArchive`, `ArchiveAwareCellReader`
    --    читав для нього `arc.*` — застарілу копію, — а правки в гарячій схемі
    --    після розархівації були невидимі.
    --
    -- ⚠ Обрано «повернути період усім і записати всіх», а не фільтр за
    --    проєктом. Фільтр породжує гірший дефект: наступна `usp_ArchiveYear`
    --    бачить непорожнє джерело, ОЧИЩАЄ `arc.*` на весь діапазон і копіює
    --    туди лише повернутий проєкт — архів сусіда знищено без сліду
    --    (з U1-01 — не знищено, а відмова 50016, але рік так і не архівується).
    --    Симетрія з архівацією (той самий набір проєктів — `doc.Period` у
    --    діапазоні) тримає журнал обох напрямів узгодженим; плюс проєкти,
    --    чиї документи реально лежать в `arc.TableInstance`.
    ------------------------------------------------------------------------
    DECLARE @Runs TABLE (RunId bigint PRIMARY KEY, ProjectId int NOT NULL);

    INSERT INTO itg.ArchiveRun (ProjectId, Direction, FromPeriodKey, ToPeriodKey, StartedAt, Status)
    OUTPUT inserted.Id, inserted.ProjectId INTO @Runs (RunId, ProjectId)
    VALUES (@ProjectId, N'FromArchive', @FromPeriodKey, @ToPeriodKey, SYSUTCDATETIME(), N'Running');

    INSERT INTO itg.ArchiveRun
        (ProjectId, Direction, FromPeriodKey, ToPeriodKey, StartedAt, Status, ErrorMessage)
    OUTPUT inserted.Id, inserted.ProjectId INTO @Runs (RunId, ProjectId)
    SELECT x.ProjectId, N'FromArchive', @FromPeriodKey, @ToPeriodKey,
           SYSUTCDATETIME(), N'Running',
           N'Спільна партиція: період повернуто прогоном проєкту '
           + CAST(@ProjectId AS nvarchar(10)) + N'.'
    FROM (SELECT d.ProjectId
            FROM doc.Period AS d
           WHERE d.PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey
          UNION
          SELECT dd.ProjectId
            FROM arc.TableInstance AS t
            JOIN doc.Document AS dd ON dd.Id = t.DocumentId
           WHERE t.PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey) AS x
    WHERE x.ProjectId <> @ProjectId;

    -- ⛔ B81 (F13 #877): позначка «архівується» — лише на НЕактивних проєктах (Status <> 1). Журнал вище свідомо пише
    --    всіх із `doc.Period` діапазону, а запобіжника, як у `usp_ArchiveYear`, тут немає: активний сусід, що завів
    --    документи в той самий ключ періоду, отримував хибне «проєкт архівований» і блокування правок на весь прогін, хоча
    --    його гарячі рядки повернення не чіпає (вставки — лише ключів, яких у `doc.*` немає). Неактивних не звужуємо до
    --    @ProjectId: їхні дані повертаються так само, і правка посеред повернення загубилася б.
    UPDATE doc.Project SET IsArchiving = 1
     WHERE Id IN (SELECT ProjectId FROM @Runs) AND Status <> 1;

    BEGIN TRY

    ------------------------------------------------------------------------
    -- КРОК 1. Копія в doc.* — ПАКЕТАМИ, кожен пакет окремою транзакцією
    -- (аудит 09.10c, U1-03; той самий keyset, що в `usp_ArchiveYear`, L10-14).
    --
    -- ⛔ Раніше весь діапазон (рік — до ~108 млн комірок) вставлявся в
    --    рядкове `doc.CellValue` з некластерними індексами ОДНІЄЮ транзакцією
    --    разом із `DELETE` з архіву. Журнал транзакцій не усікається до
    --    `COMMIT` (десятки ГБ, ризик 9002 і відкату такої ж тривалості), а
    --    тисячі X-замків ескалювали до X на ВСЮ таблицю: правки комірок у всіх
    --    періодах отримували 409 на весь час повернення.
    --
    -- ⚠ Атомарність ЗА НАСЛІДКОМ зберігається без однієї великої транзакції:
    --    - архів не чіпається до повної звірки (КРОК 2), тож збій посередині
    --      лишає `arc.*` цілим, а журнал — `Failed`;
    --    - ⛔ Z6-01 (аудит 8-го кола): читачі продукту (`NormalizedCellStore`,
    --      `RowStore`, правило F-13) журнал НЕ питають — вони йдуть в архів лише
    --      тоді, коли гаряча вибірка порожня. Тож закомічені пакети посеред
    --      екземпляра показувалися б як «гарячі» дані з дірками замість архіву.
    --      Тому `CATCH` нижче ПРИБИРАЄ часткову копію: кожен екземпляр, який
    --      у `doc.*` збігається з архівом до поля (екземпляр, усі його рядки й
    --      комірки), видаляється з `doc.*` окремою транзакцією — і F-13 знову
    --      веде читача в архів. Видаляється лише те, що лежить в `arc.*`
    --      тотожною копією; екземпляр з будь-якою розбіжністю чи гарячим
    --      надлишком лишається як є і рахується в журналі;
    --    - ⚠ Скасування запиту клієнтом (attention) чи обрив з'єднання `CATCH`
    --      не виконують: журнал лишається `Running`, `IsArchiving = 1`, часткова
    --      копія — у `doc.*`. Такий прогін треба одразу повторити (runbook §7.1);
    --    - вставки ідемпотентні (`NOT EXISTS` по ключу), тож повтор пропускає
    --      вже повернуті рядки і не падає на PK. Саме від застрягання на PK
    --      колись рятувала одна транзакція: версія ще раніше комітила кожну
    --      вставку окремо БЕЗ `NOT EXISTS`;
    --    - частково повернений діапазон не дасть себе переархівувати з
    --      втратою: `usp_ArchiveYear` бачить рядки `arc.*` без оригіналу в
    --      `doc.*` і відмовляє (50016, U1-01) — спершу довести повернення.
    --
    -- ⚠ Порядок зворотний до архівації: спершу батьківські рядки, потім
    --    комірки — інакше FK не дає вставити комірку без свого рядка. Тому
    --    для кожного періоду: усі пакети екземплярів, потім рядків, потім
    --    комірок.
    --
    -- ⚠ `NOT EXISTS` — не маскування конфлікту: уже наявний рядок не
    --    перезаписується, чи він збігається з архівом, вирішує звірка КРОКУ 2.
    --
    -- ⚠ Журнал `Running` записано ДО копії навмисно: збій не повинен стерти
    --    слід прогону, а `CATCH` нижче ставить йому `Failed`.
    ------------------------------------------------------------------------
    SET @k = @FromPeriodKey;

    WHILE @k <= @ToPeriodKey
    BEGIN
        SET @lastId = NULL;
        WHILE 1 = 1
        BEGIN
            SET @hiId = NULL;
            SELECT @hiId = MAX(b.Id)
            FROM (SELECT TOP (@BatchSize) Id FROM arc.TableInstance
                   WHERE PeriodKey = @k AND (@lastId IS NULL OR Id > @lastId)
                   ORDER BY Id) AS b
            OPTION (RECOMPILE);

            IF @hiId IS NULL BREAK;

            INSERT INTO doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
            SELECT a.PeriodKey, a.Id, a.DocumentId, a.TableDefId, a.CreatedAt, a.ModifiedAt, a.SheetCopyId
            FROM arc.TableInstance AS a
            WHERE a.PeriodKey = @k
              AND (@lastId IS NULL OR a.Id > @lastId) AND a.Id <= @hiId
              AND NOT EXISTS (SELECT 1 FROM doc.TableInstance AS d
                               WHERE d.PeriodKey = a.PeriodKey AND d.Id = a.Id)
            OPTION (RECOMPILE);

            SET @lastId = @hiId;
        END;

        -- D4 аудиту: `IsOrphaned` — з архіву, а не жорсткий 0. Інакше осиротілий
        -- рядок після архівування+відновлення переставав блокувати подання
        -- (ECR-SUB-4221) до наступного нічного перерахунку.
        SET @lastId = NULL;
        WHILE 1 = 1
        BEGIN
            SET @hiId = NULL;
            SELECT @hiId = MAX(b.Id)
            FROM (SELECT TOP (@BatchSize) Id FROM arc.TableRow
                   WHERE PeriodKey = @k AND (@lastId IS NULL OR Id > @lastId)
                   ORDER BY Id) AS b
            OPTION (RECOMPILE);

            IF @hiId IS NULL BREAK;

            INSERT INTO doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal,
                                      IsDeleted, IsOrphaned, ModifiedAt)
            SELECT a.PeriodKey, a.Id, a.TableInstanceId, a.RowKey, a.RowDefId, a.Ordinal,
                   a.IsDeleted, a.IsOrphaned, a.ModifiedAt
            FROM arc.TableRow AS a
            WHERE a.PeriodKey = @k
              AND (@lastId IS NULL OR a.Id > @lastId) AND a.Id <= @hiId
              AND NOT EXISTS (SELECT 1 FROM doc.TableRow AS d
                               WHERE d.PeriodKey = a.PeriodKey AND d.Id = a.Id)
            OPTION (RECOMPILE);

            SET @lastId = @hiId;
        END;

        -- Комірки — двоколонковий keyset (TableRowId, ColumnDefId): межа пакета
        -- може впасти посередині рядка. Верхня межа обчислюється наперед, і
        -- INSERT копіює рівно діапазон (last, hi].
        SELECT @lastRow = NULL, @lastCol = NULL;
        WHILE 1 = 1
        BEGIN
            SELECT @hiRow = NULL, @hiCol = NULL;
            SELECT TOP (1) @hiRow = b.TableRowId, @hiCol = b.ColumnDefId
            FROM (SELECT TOP (@BatchSize) TableRowId, ColumnDefId
                    FROM arc.CellValue
                   WHERE PeriodKey = @k
                     AND (@lastRow IS NULL OR TableRowId > @lastRow
                          OR (TableRowId = @lastRow AND ColumnDefId > @lastCol))
                   ORDER BY TableRowId, ColumnDefId) AS b
            ORDER BY b.TableRowId DESC, b.ColumnDefId DESC
            OPTION (RECOMPILE);

            IF @hiRow IS NULL BREAK;

            INSERT INTO doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString,
                                       ValueNumeric, ValueDate, ValueBool, ValueRegistryEntryId,
                                       ValueUnitId, IsCalculated, IsEmpty)
            SELECT a.PeriodKey, a.TableRowId, a.ColumnDefId, a.TableDefId, a.ValueString,
                   a.ValueNumeric, a.ValueDate, a.ValueBool, a.ValueRegistryEntryId,
                   a.ValueUnitId, a.IsCalculated, a.IsEmpty
            FROM arc.CellValue AS a
            WHERE a.PeriodKey = @k
              AND (@lastRow IS NULL OR a.TableRowId > @lastRow
                   OR (a.TableRowId = @lastRow AND a.ColumnDefId > @lastCol))
              AND (a.TableRowId < @hiRow OR (a.TableRowId = @hiRow AND a.ColumnDefId <= @hiCol))
              AND NOT EXISTS (SELECT 1 FROM doc.CellValue AS d
                               WHERE d.PeriodKey = a.PeriodKey AND d.TableRowId = a.TableRowId
                                 AND d.ColumnDefId = a.ColumnDefId)
            OPTION (RECOMPILE);

            SELECT @lastRow = @hiRow, @lastCol = @hiCol;
        END;

        -- Feature (j): month parts back by their logical key (a new identity — the key is the cell + part number).
        INSERT INTO doc.CellPermitPart (PeriodKey, DocumentId, TableDefId, SheetCopyId, RowKey, ColumnDefId, PartNo,
                                        RegistryEntryId, DayFrom, DayTo, ValueNumeric, MethodologyId, OutputCode, SubstanceEntryId)
        SELECT a.PeriodKey, a.DocumentId, a.TableDefId, a.SheetCopyId, a.RowKey, a.ColumnDefId, a.PartNo,
               a.RegistryEntryId, a.DayFrom, a.DayTo, a.ValueNumeric, a.MethodologyId, a.OutputCode, a.SubstanceEntryId
        FROM arc.CellPermitPart AS a
        WHERE a.PeriodKey = @k
          AND NOT EXISTS (SELECT 1 FROM doc.CellPermitPart AS d
                           WHERE d.PeriodKey = a.PeriodKey AND d.DocumentId = a.DocumentId
                             AND d.TableDefId = a.TableDefId
                             AND (d.SheetCopyId = a.SheetCopyId OR (d.SheetCopyId IS NULL AND a.SheetCopyId IS NULL))
                             AND d.RowKey = a.RowKey AND d.ColumnDefId = a.ColumnDefId AND d.PartNo = a.PartNo);

        -- Debt «ar»: styles and overrides back by their primary key (no FK to the rows — order is free; after the
        -- cells only to keep «parents first» readable). Idempotent like the rest of step 1.
        INSERT INTO doc.CellStyle (PeriodKey, TableRowId, ColumnDefId, BackgroundHex, ForegroundHex, IsBold,
                                   UpdatedAt, UpdatedByUserId)
        SELECT a.PeriodKey, a.TableRowId, a.ColumnDefId, a.BackgroundHex, a.ForegroundHex, a.IsBold,
               a.UpdatedAt, a.UpdatedByUserId
        FROM arc.CellStyle AS a
        WHERE a.PeriodKey = @k
          AND NOT EXISTS (SELECT 1 FROM doc.CellStyle AS d
                           WHERE d.PeriodKey = a.PeriodKey AND d.TableRowId = a.TableRowId
                             AND d.ColumnDefId = a.ColumnDefId);

        INSERT INTO doc.CellFormulaOverride (PeriodKey, TableRowId, ColumnDefId, TableInstanceId, Reason, SetAt,
                                             SetByUserId, SourceKind, BindingId)
        SELECT a.PeriodKey, a.TableRowId, a.ColumnDefId, a.TableInstanceId, a.Reason, a.SetAt, a.SetByUserId,
               a.SourceKind, a.BindingId
        FROM arc.CellFormulaOverride AS a
        WHERE a.PeriodKey = @k
          AND NOT EXISTS (SELECT 1 FROM doc.CellFormulaOverride AS d
                           WHERE d.PeriodKey = a.PeriodKey AND d.TableRowId = a.TableRowId
                             AND d.ColumnDefId = a.ColumnDefId);

        -- F-11: результати знімка назад у `calc.CalculationResult` — гарячі копії `usp_ArchiveYear` прибрав після
        -- звірки, а прибрати знімок (КРОК 2) можна лише тоді, коли кожен його рядок знову лежить у гарячій таблиці.
        -- Лише період із маркером (без маркера знімок — незавершена копія, оригінали якої не прибиралися). Ті самі Id
        -- (послідовність `calc.CalculationResultSeq` їх не видає вдруге), keyset за Id, `NOT EXISTS` — повтор після
        -- збою і рік, заархівований до F-11 (копії ще на місці), нічого не дублюють; тотожність звіряє КРОК 2.
        -- ⚠ FK_CRes_Run: прогони `calc.CalculationRun` не переносяться, тож вони на місці; зниклий прогін — помилка
        --    ключа, архів цілий (КРОК 2 не почався), прогін `Failed`.
        -- H04: in portions of at most 2000 rows, each a transaction of its own: above 5000 locks SQL Server locks the whole table, and every
        -- calculation of any month would wait. Until step 2 the mark is there, so nobody reads the rows that are back already; after a stop the
        -- next return adds the rest, or the nightly removal takes them away again. The archive has no key to go along, its copy of the month has.
        IF EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod WHERE PeriodKey = @k)
        BEGIN
            DROP TABLE IF EXISTS #back;
            SELECT a.Id, a.CalculationRunId, a.MethodologyVersionId, a.DocumentId, a.SourceRowKey, a.SubstanceEntryId, a.OutputCode, a.Value,
                   a.UnitId, a.Kind, a.TableInstanceId, a.CalcSubjectId
            INTO #back
            FROM arc.CalculationResult AS a
            WHERE a.PeriodKey = @k;
            CREATE CLUSTERED INDEX IX_back ON #back (Id);

            SELECT @lastId = MIN(Id) - 1 FROM #back;
            WHILE 1 = 1
            BEGIN
                SET @hiId = NULL;
                SELECT @hiId = MAX(b.Id)
                FROM (SELECT TOP (CASE WHEN @BatchSize < 2000 THEN @BatchSize ELSE 2000 END) Id FROM #back WHERE Id > @lastId ORDER BY Id) AS b;

                IF @hiId IS NULL BREAK;

                INSERT INTO calc.CalculationResult
                    (PeriodKey, Id, CalculationRunId, MethodologyVersionId, DocumentId, SourceRowKey, SubstanceEntryId,
                     OutputCode, Value, UnitId, Kind, TableInstanceId, CalcSubjectId)
                SELECT @k, a.Id, a.CalculationRunId, a.MethodologyVersionId, a.DocumentId, a.SourceRowKey,
                       a.SubstanceEntryId, a.OutputCode, a.Value, a.UnitId, a.Kind, a.TableInstanceId, a.CalcSubjectId
                FROM #back AS a
                WHERE a.Id > @lastId AND a.Id <= @hiId
                  AND NOT EXISTS (SELECT 1 FROM calc.CalculationResult AS d
                                   WHERE d.PeriodKey = @k AND d.Id = a.Id)
                OPTION (LOOP JOIN);

                SET @lastId = @hiId;
            END;
        END;

        SET @k = @k + 1;
    END;

    ------------------------------------------------------------------------
    -- КРОК 2. Звірка й прибирання архіву — ОДНА коротка транзакція.
    --
    -- ⛔ Архів діапазону прибирається ЛИШЕ після збігу всіх сум і в тій
    --    самій транзакції, що й звірка: або дані в гарячій схемі й архів
    --    порожній, або архів цілий — стану «архів частково стерто» не буває.
    --
    -- ⚠ Звірка — ПО КЛЮЧАХ архіву, а не «усе в партиції». Гаряча партиція
    --    може вже містити інші рядки (нові документи після архівації), і
    --    `COUNT(*)` по ній давав хибну розбіжність; а звірка по ключах ще й
    --    ловить наявний рядок з іншим значенням.
    --
    -- ⚠ Саме прибирання робить повтор безпечним: другий виклик бачить
    --    порожній архів і нічого не вставляє, а не падає на PK.
    --
    -- ⚠ У цій транзакції — лише читання і `DELETE` з колонстору `arc.*`
    --    (позначки видалення), жодної вставки в рядкові індекси `doc.*`:
    --    X-замки на гарячих таблицях вона не бере.
    ------------------------------------------------------------------------
    BEGIN TRAN;

        SET @k = @FromPeriodKey;

        WHILE @k <= @ToPeriodKey
        BEGIN
            SELECT @srcCells = COUNT_BIG(*), @srcSum = ISNULL(SUM(ValueNumeric), 0)
            FROM arc.CellValue WHERE PeriodKey = @k;
            SELECT @srcRows = COUNT_BIG(*) FROM arc.TableRow      WHERE PeriodKey = @k;
            SELECT @srcInst = COUNT_BIG(*) FROM arc.TableInstance WHERE PeriodKey = @k;

            SELECT @dstCells = COUNT_BIG(*), @dstSum = ISNULL(SUM(d.ValueNumeric), 0)
            FROM arc.CellValue AS a
            JOIN doc.CellValue AS d
              ON d.PeriodKey = a.PeriodKey AND d.TableRowId = a.TableRowId
             AND d.ColumnDefId = a.ColumnDefId
            WHERE a.PeriodKey = @k;

            SELECT @dstRows = COUNT_BIG(*)
            FROM arc.TableRow AS a
            JOIN doc.TableRow AS d ON d.PeriodKey = a.PeriodKey AND d.Id = a.Id
            WHERE a.PeriodKey = @k;

            SELECT @dstInst = COUNT_BIG(*)
            FROM arc.TableInstance AS a
            JOIN doc.TableInstance AS d ON d.PeriodKey = a.PeriodKey AND d.Id = a.Id
            WHERE a.PeriodKey = @k;

            -- Debt «ar»: styles and overrides — by the archive's keys, like the rows above.
            SELECT @srcStyles = COUNT_BIG(*) FROM arc.CellStyle WHERE PeriodKey = @k;
            SELECT @dstStyles = COUNT_BIG(*)
            FROM arc.CellStyle AS a
            JOIN doc.CellStyle AS d
              ON d.PeriodKey = a.PeriodKey AND d.TableRowId = a.TableRowId AND d.ColumnDefId = a.ColumnDefId
            WHERE a.PeriodKey = @k;
            SELECT @srcOverrides = COUNT_BIG(*) FROM arc.CellFormulaOverride WHERE PeriodKey = @k;
            SELECT @dstOverrides = COUNT_BIG(*)
            FROM arc.CellFormulaOverride AS a
            JOIN doc.CellFormulaOverride AS d
              ON d.PeriodKey = a.PeriodKey AND d.TableRowId = a.TableRowId AND d.ColumnDefId = a.ColumnDefId
            WHERE a.PeriodKey = @k;

            -- ⛔ D-12 (аудит 2026-11): частини місяця — за логічним ключем архіву і ТОТОЖНИМ значенням (як комірки).
            --    Доти частини були єдиною таблицею arc.*, яку розархівація не звіряла: гарячий рядок із тим самим
            --    ключем, але іншим значенням тихо замінював архівний (вставка кроку 1 іде з NOT EXISTS).
            SELECT @srcParts = COUNT_BIG(*) FROM arc.CellPermitPart WHERE PeriodKey = @k;
            SELECT @dstParts = COUNT_BIG(*)
            FROM arc.CellPermitPart AS a
            JOIN doc.CellPermitPart AS d
              ON d.PeriodKey = a.PeriodKey AND d.DocumentId = a.DocumentId AND d.TableDefId = a.TableDefId
             AND (d.SheetCopyId = a.SheetCopyId OR (d.SheetCopyId IS NULL AND a.SheetCopyId IS NULL))
             AND d.RowKey = a.RowKey AND d.ColumnDefId = a.ColumnDefId AND d.PartNo = a.PartNo
             AND EXISTS (SELECT a.RegistryEntryId, a.DayFrom, a.DayTo, a.ValueNumeric, a.MethodologyId, a.OutputCode, a.SubstanceEntryId
                         INTERSECT SELECT d.RegistryEntryId, d.DayFrom, d.DayTo, d.ValueNumeric, d.MethodologyId, d.OutputCode, d.SubstanceEntryId)
            WHERE a.PeriodKey = @k;

            -- F-11: кожен результат знімка (період із маркером) має в `calc.CalculationResult` ТОТОЖНОГО двійника —
            --    той самий ключ і рівні всі колонки (як частини D-12 вище). Інакше знімок не прибирається: 50011.
            SELECT @srcRes = COUNT_BIG(*)
            FROM arc.CalculationResult AS a
            WHERE a.PeriodKey = @k
              AND EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS m WHERE m.PeriodKey = a.PeriodKey);
            SELECT @dstRes = COUNT_BIG(*)
            FROM arc.CalculationResult AS a
            WHERE a.PeriodKey = @k
              AND EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS m WHERE m.PeriodKey = a.PeriodKey)
              AND EXISTS (SELECT 1 FROM calc.CalculationResult AS d
                           WHERE d.PeriodKey = a.PeriodKey AND d.Id = a.Id
                             AND EXISTS (SELECT a.CalculationRunId, a.MethodologyVersionId, a.DocumentId,
                                                a.SourceRowKey COLLATE Latin1_General_BIN2, a.SubstanceEntryId,
                                                a.OutputCode COLLATE Latin1_General_BIN2, a.Value, a.UnitId,
                                                CAST(a.Kind AS int), a.TableInstanceId, a.CalcSubjectId
                                         INTERSECT
                                         SELECT d.CalculationRunId, d.MethodologyVersionId, d.DocumentId,
                                                d.SourceRowKey COLLATE Latin1_General_BIN2, d.SubstanceEntryId,
                                                d.OutputCode COLLATE Latin1_General_BIN2, d.Value, d.UnitId,
                                                CAST(d.Kind AS int), d.TableInstanceId, d.CalcSubjectId));

            IF @srcCells <> @dstCells OR @srcSum <> @dstSum
               OR @srcRows <> @dstRows OR @srcInst <> @dstInst
               OR @srcStyles <> @dstStyles OR @srcOverrides <> @dstOverrides
               OR @srcParts <> @dstParts OR @srcRes <> @dstRes
                THROW 50011, N'Розбіжність кількості рядків або сум при розархівації.', 1;

            SET @moved = @moved + @srcCells + @srcRows + @srcInst;

            UPDATE itg.ArchiveRun
               SET RowsMoved = RowsMoved
                             + CASE WHEN ProjectId = @ProjectId THEN @srcCells ELSE 0 END,
                   LastDonePeriodKey = @k
             WHERE Id IN (SELECT RunId FROM @Runs);

            SET @k = @k + 1;
        END

        -- R4: from here on the restored months would follow the present bindings, and the archive's own copy goes below. An
        --    approved sheet that holds no bindings yet takes them from that copy: the month keeps the result it was approved with.
        DECLARE @frz TABLE (Grp int NOT NULL PRIMARY KEY, SheetDefId int NOT NULL, ContentHash binary(32) NULL, SetId int NULL);
        DECLARE @frzItem TABLE (Grp int NOT NULL, BindingId int NOT NULL, TableDefId int NOT NULL, ColumnDefId int NOT NULL,
                                MethodologyId int NOT NULL, OutputCode nvarchar(64) NOT NULL, MatchJson nvarchar(max) NOT NULL,
                                PRIMARY KEY (Grp, BindingId));
        DECLARE @frzNew TABLE (Id int NOT NULL PRIMARY KEY, SheetDefId int NOT NULL, ContentHash binary(32) NOT NULL);
        DECLARE @frzMonth TABLE (Grp int NOT NULL PRIMARY KEY, PeriodKey int NOT NULL, SheetDefId int NOT NULL);

        INSERT INTO @frzMonth (Grp, PeriodKey, SheetDefId)
        SELECT ROW_NUMBER() OVER (ORDER BY x.PeriodKey, x.SheetDefId), x.PeriodKey, x.SheetDefId
        FROM  (SELECT DISTINCT a.PeriodKey, a.SheetDefId
               FROM   wf.ApprovalState AS a
               JOIN   arc.CalcSnapshotPeriod AS m ON m.PeriodKey = a.PeriodKey
               JOIN   cfg.SheetDef AS sd ON sd.Id = a.SheetDefId
               JOIN   cfg.TemplateVersion AS v ON v.Id = sd.TemplateVersionId
               WHERE  a.PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey
                 AND  a.Status = 2 AND a.ApprovedBindingSetId IS NULL AND v.WorkflowMode = 0
                 -- Only where the archive has this sheet of the document. After a version migration the approval is on the sheet of the
                 -- new version and the copy on the tables of the old one: nothing would match, and an EMPTY set would say "approved
                 -- without bindings". Unknown stays NULL.
                 AND  EXISTS (SELECT 1 FROM arc.TableInstance AS ti JOIN cfg.TableDef AS t ON t.Id = ti.TableDefId
                                 WHERE ti.PeriodKey = a.PeriodKey AND ti.DocumentId = a.DocumentId AND t.SheetDefId = a.SheetDefId)) AS x;

        INSERT INTO @frz (Grp, SheetDefId) SELECT Grp, SheetDefId FROM @frzMonth;

        INSERT INTO @frzItem (Grp, BindingId, TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson)
        SELECT f.Grp, b.Id, b.TableDefId, b.ColumnDefId, b.MethodologyId, b.OutputCode, b.MatchJson
        FROM   @frzMonth AS f
        JOIN   cfg.TableDef AS t ON t.SheetDefId = f.SheetDefId
        JOIN   arc.CalcSnapshotBinding AS b ON b.PeriodKey = f.PeriodKey AND b.TableDefId = t.Id
        WHERE  b.IsActive = 1;

        -- BEGIN approved-binding-set (the same text everywhere, see ApprovedBindingSetSql)
        -- One hash per binding, then one of all: SQL Server 2016 joins texts only by FOR XML, and that fails on a control character.
        UPDATE g
        SET    g.ContentHash = HASHBYTES('SHA2_256', ISNULL(c.Content, N''))
        FROM   @frz g
        OUTER APPLY (SELECT (SELECT CONVERT(nvarchar(64), HASHBYTES('SHA2_256', CONCAT(
                                        i.BindingId, N'|', i.TableDefId, N'|', i.ColumnDefId, N'|', i.MethodologyId, N'|',
                                        DATALENGTH(i.OutputCode), N'|', i.OutputCode, N'|', i.MatchJson)), 2) AS [text()]
                             FROM   @frzItem i
                             WHERE  i.Grp = g.Grp
                             ORDER BY i.BindingId
                             FOR XML PATH(N''), TYPE).value(N'(./text())[1]', N'nvarchar(max)') AS Content) c;

        UPDATE g
        SET    g.SetId = s.Id
        FROM   @frz g
        JOIN   cfg.ApprovedBindingSet s ON s.SheetDefId = g.SheetDefId AND s.ContentHash = g.ContentHash;

        IF EXISTS (SELECT 1 FROM @frz WHERE SetId IS NULL)
        BEGIN
            DELETE FROM @frzNew;

            INSERT INTO cfg.ApprovedBindingSet (SheetDefId, ContentHash)
            OUTPUT inserted.Id, inserted.SheetDefId, inserted.ContentHash INTO @frzNew (Id, SheetDefId, ContentHash)
            SELECT DISTINCT g.SheetDefId, g.ContentHash
            FROM   @frz g
            WHERE  g.SetId IS NULL
              AND  NOT EXISTS (SELECT 1 FROM cfg.ApprovedBindingSet s WITH (UPDLOCK, HOLDLOCK)
                               WHERE s.SheetDefId = g.SheetDefId AND s.ContentHash = g.ContentHash);

            INSERT INTO cfg.ApprovedBindingSetItem (SetId, BindingId, TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson)
            SELECT n.Id, i.BindingId, i.TableDefId, i.ColumnDefId, i.MethodologyId, i.OutputCode, i.MatchJson
            FROM   @frzNew n
            JOIN   (SELECT SheetDefId, ContentHash, MIN(Grp) AS Grp FROM @frz WHERE SetId IS NULL GROUP BY SheetDefId, ContentHash) f
                   ON f.SheetDefId = n.SheetDefId AND f.ContentHash = n.ContentHash
            JOIN   @frzItem i ON i.Grp = f.Grp;

            UPDATE g
            SET    g.SetId = s.Id
            FROM   @frz g
            JOIN   cfg.ApprovedBindingSet s ON s.SheetDefId = g.SheetDefId AND s.ContentHash = g.ContentHash
            WHERE  g.SetId IS NULL;
        END;
        -- END approved-binding-set

        UPDATE a
        SET    a.ApprovedBindingSetId = g.SetId
        FROM   wf.ApprovalState AS a
        JOIN   @frzMonth AS f ON f.PeriodKey = a.PeriodKey AND f.SheetDefId = a.SheetDefId
        JOIN   @frz AS g ON g.Grp = f.Grp
        WHERE  a.Status = 2 AND a.ApprovedBindingSetId IS NULL
          AND  EXISTS (SELECT 1 FROM arc.TableInstance AS ti JOIN cfg.TableDef AS t ON t.Id = ti.TableDefId
                                 WHERE ti.PeriodKey = a.PeriodKey AND ti.DocumentId = a.DocumentId AND t.SheetDefId = a.SheetDefId);

        -- What stays unknown is said in the journal of the run (and counted by the health check `approvedcontent`).
        UPDATE r
        SET    r.ErrorMessage = LEFT(CONCAT(r.ErrorMessage + N' ', N'Approved sheet months without stored result bindings: ', u.N,
                                            N'. They follow the present bindings. Run tools/approved-content/Freeze-ApprovedBindings.sql.'), 2000)
        FROM   itg.ArchiveRun AS r
        JOIN   @Runs AS rr ON rr.RunId = r.Id
        JOIN  (SELECT dd.ProjectId, COUNT(*) AS N
               FROM   wf.ApprovalState AS a
               JOIN   doc.Document AS dd ON dd.Id = a.DocumentId
               JOIN   arc.CalcSnapshotPeriod AS m ON m.PeriodKey = a.PeriodKey
               JOIN   cfg.SheetDef AS sd ON sd.Id = a.SheetDefId
               JOIN   cfg.TemplateVersion AS v ON v.Id = sd.TemplateVersionId
               WHERE  a.PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey
                 AND  a.Status = 2 AND a.ApprovedBindingSetId IS NULL AND v.WorkflowMode = 0
               GROUP BY dd.ProjectId) AS u ON u.ProjectId = rr.ProjectId;

        DELETE FROM arc.CellValue     WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;
        DELETE FROM arc.TableRow      WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;
        DELETE FROM arc.TableInstance WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;
        DELETE FROM arc.CellPermitPart WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;
        DELETE FROM arc.CellStyle      WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;
        DELETE FROM arc.CellFormulaOverride WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;

        -- P4 (project-window §10.4, рішення П1): знімок обчислених значень діапазону — лише ПІСЛЯ збігу всіх сум і в тій
        -- самій транзакції, що прибирання `arc.CellValue`: дані в гарячій схемі читають живі `calc.*`/`cfg.*`, а повторна
        -- архівація зніме знімок заново. Збій вище відкочує й це — знімок і маркер лишаються з архівом.
        DELETE FROM arc.CalcSnapshotPeriod  WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;
        DELETE FROM arc.CalculationResult   WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;
        DELETE FROM arc.CalcSnapshotRun     WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;
        DELETE FROM arc.CalcSnapshotBinding WHERE PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey;

        -- H04: in the same commit as the data. A stop between the two would leave the emptied archive as the answer of the journal.
        UPDATE itg.ArchiveRun
           SET Status = N'Completed', FinishedAt = SYSUTCDATETIME(),
               ErrorMessage = CASE WHEN @moved = 0 AND ErrorMessage IS NULL
                                   THEN N'Архів діапазону порожній: період уже повернуто або не архівувався.'
                                   ELSE ErrorMessage END
         WHERE Id IN (SELECT RunId FROM @Runs);
        UPDATE doc.Project SET IsArchiving = 0 WHERE Id IN (SELECT ProjectId FROM @Runs);

    COMMIT;

    END TRY
    BEGIN CATCH
        IF @@TRANCOUNT > 0 ROLLBACK;

        DECLARE @errMessage nvarchar(2048) = ERROR_MESSAGE();
        DECLARE @undoNote nvarchar(1000) = N'';
        DECLARE @undoFailed bit = 0;

        -- ⚠ Знахідка — ПІСЛЯ відкату, інакше відкотилася б разом із ним.
        IF ERROR_NUMBER() = 50011
            INSERT INTO aud.ConsistencyIssue (DetectedAt, Severity, RuleCode, EntityType, EntityId, Message)
            VALUES (SYSUTCDATETIME(), 3, N'RESTORE_CHECKSUM', N'Period', @k,
                    N'Розбіжність при розархівації; дані архіву збережено.');

        --------------------------------------------------------------------
        -- ⛔ Z6-01. Прибирання часткової копії з `doc.*`.
        --
        --    Читачі (F-13) обирають гарячу схему, щойно в ній є хоч один рядок
        --    екземпляра, і журналу не питають. Закомічені пакети КРОКУ 1
        --    лишали екземпляр із частиною комірок — людина бачила дірки замість
        --    архіву, розрахунок рахував на неповних входах.
        --
        -- ⚠ Сюди доходимо лише з цілим архівом: прибирання `arc.*` — остання
        --    дія транзакції КРОКУ 2 перед `COMMIT`, і будь-яка помилка до нього
        --    її відкотила. Тому видалення лише того, що має ТОТОЖНУ копію в
        --    `arc.*`, не може знищити жодного значення.
        --
        -- ⚠ Одиниця — ЕКЗЕМПЛЯР цілком (він сам, усі його рядки й комірки),
        --    одна транзакція на екземпляр: обірване прибирання не лишає
        --    екземпляр наполовину. Екземпляр із будь-якою розбіжністю чи
        --    гарячим надлишком (комірка без двійника, змінене значення,
        --    перерахований результат) НЕ чіпається — він рахується в журналі.
        --
        -- ⚠ Рядки порівнюються з `COLLATE Latin1_General_BIN2`: база CI, і
        --    правка лише регістру інакше вважалася б «тотожною».
        --------------------------------------------------------------------
        BEGIN TRY
            -- H10: RowCnt and MaxVersion - the rows as they were when they were found identical to the archive (every edit of a cell gives
            -- its row a new version). TableVersion - the same for the table: a calculation writes its cells and then the table, not the rows.
            DECLARE @undo TABLE (PeriodKey int NOT NULL, Id bigint NOT NULL, RowCnt bigint NOT NULL, MaxVersion bigint NOT NULL,
                                 TableVersion bigint NOT NULL,
                                 PRIMARY KEY (PeriodKey, Id));
            DECLARE @undoInst bigint = 0, @undoRows bigint = 0, @undoCells bigint = 0, @undoKept bigint = 0;
            DECLARE @uPk int, @uId bigint, @uCells bigint;

            -- F388: the most keys of one statement. At 5,000 locks of a statement the server takes the whole table; the parts share the
            -- transaction of the instance, so a stop between them brings all of it back.
            DECLARE @uMost int = 2000, @uPart int, @uParts int, @uDone int, @uRowCnt bigint, @uMaxVersion bigint, @uLastKey nvarchar(100);
            DECLARE @uRows TABLE (Part int NOT NULL, Id bigint NOT NULL, PRIMARY KEY (Part, Id));

            INSERT INTO @undo (PeriodKey, Id, RowCnt, MaxVersion, TableVersion)
            SELECT d.PeriodKey, d.Id, seen.RowCnt, seen.MaxVersion, CAST(d.RowVersion AS bigint)
            FROM doc.TableInstance AS d
            CROSS APPLY (SELECT COUNT_BIG(*) AS RowCnt, ISNULL(MAX(CAST(r.RowVersion AS bigint)), 0) AS MaxVersion
                           FROM doc.TableRow AS r
                          WHERE r.PeriodKey = d.PeriodKey AND r.TableInstanceId = d.Id) AS seen
            WHERE d.PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey
              AND EXISTS (SELECT 1 FROM arc.TableInstance AS a
                           WHERE a.PeriodKey = d.PeriodKey AND a.Id = d.Id
                             AND EXISTS (SELECT a.DocumentId, a.TableDefId, a.CreatedAt, a.ModifiedAt
                                         INTERSECT
                                         SELECT d.DocumentId, d.TableDefId, d.CreatedAt, d.ModifiedAt))
              AND NOT EXISTS (SELECT 1 FROM doc.TableRow AS r
                               WHERE r.PeriodKey = d.PeriodKey AND r.TableInstanceId = d.Id
                                 AND NOT EXISTS (
                                     SELECT 1 FROM arc.TableRow AS ar
                                      WHERE ar.PeriodKey = r.PeriodKey AND ar.Id = r.Id
                                        AND EXISTS (SELECT ar.TableInstanceId, ar.RowKey COLLATE Latin1_General_BIN2,
                                                           ar.RowDefId, ar.Ordinal, ar.IsDeleted, ar.IsOrphaned, ar.ModifiedAt
                                                    INTERSECT
                                                    SELECT r.TableInstanceId, r.RowKey COLLATE Latin1_General_BIN2,
                                                           r.RowDefId, r.Ordinal, r.IsDeleted, r.IsOrphaned, r.ModifiedAt)))
              AND NOT EXISTS (SELECT 1 FROM doc.TableRow AS r
                               JOIN doc.CellValue AS c ON c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id
                               WHERE r.PeriodKey = d.PeriodKey AND r.TableInstanceId = d.Id
                                 AND NOT EXISTS (
                                     SELECT 1 FROM arc.CellValue AS ac
                                      WHERE ac.PeriodKey = c.PeriodKey AND ac.TableRowId = c.TableRowId
                                        AND ac.ColumnDefId = c.ColumnDefId
                                        AND EXISTS (SELECT ac.TableDefId, ac.ValueString COLLATE Latin1_General_BIN2,
                                                           ac.ValueNumeric, ac.ValueDate, ac.ValueBool,
                                                           CAST(ac.ValueRegistryEntryId AS bigint), ac.ValueUnitId,
                                                           ac.IsCalculated, ac.IsEmpty
                                                    INTERSECT
                                                    SELECT c.TableDefId, c.ValueString COLLATE Latin1_General_BIN2,
                                                           c.ValueNumeric, c.ValueDate, c.ValueBool,
                                                           CAST(c.ValueRegistryEntryId AS bigint), c.ValueUnitId,
                                                           c.IsCalculated, c.IsEmpty)));

            -- Екземпляри з двійником в архіві, які прибирання лишає (розбіжність чи надлишок).
            SELECT @undoKept = COUNT_BIG(*)
            FROM doc.TableInstance AS d
            WHERE d.PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey
              AND EXISTS (SELECT 1 FROM arc.TableInstance AS a WHERE a.PeriodKey = d.PeriodKey AND a.Id = d.Id)
              AND NOT EXISTS (SELECT 1 FROM @undo AS u WHERE u.PeriodKey = d.PeriodKey AND u.Id = d.Id);

            WHILE 1 = 1
            BEGIN
                SELECT @uPk = NULL, @uId = NULL;
                SELECT TOP (1) @uPk = PeriodKey, @uId = Id FROM @undo ORDER BY PeriodKey, Id;
                IF @uId IS NULL BREAK;

                BEGIN TRAN;
                    -- F388: every statement seeks by the keys of this instance. A join of the period read all rows and cells of the other projects
                    -- in it, with locks of update, so the undo waited for anybody who edited there.
                    -- H10: the rows first, in the order of every edit (NormalizedCellStore.ApplyAsync: the row, then its cells). Cells before
                    -- rows was a deadlock with an edit that holds a row and goes on to its cells. What such an edit has saved stays.
                    SELECT @uRowCnt = 0, @uMaxVersion = 0, @uLastKey = N'', @uDone = @uMost;
                    WHILE @uDone = @uMost
                    BEGIN
                        SELECT @uDone = COUNT(*), @uRowCnt = @uRowCnt + COUNT(*), @uLastKey = MAX(k.RowKey),
                               @uMaxVersion = CASE WHEN MAX(k.Version) > @uMaxVersion THEN MAX(k.Version) ELSE @uMaxVersion END
                        FROM (SELECT TOP (@uMost) r.RowKey, CAST(r.RowVersion AS bigint) AS Version
                                FROM doc.TableRow AS r WITH (UPDLOCK, HOLDLOCK, ROWLOCK, FORCESEEK (UQ_TableRow_Key (PeriodKey, TableInstanceId, RowKey)))
                               WHERE r.PeriodKey = @uPk AND r.TableInstanceId = @uId AND r.RowKey > @uLastKey
                               ORDER BY r.RowKey) AS k
                        OPTION (MAXDOP 1, LOOP JOIN);
                    END;

                    IF NOT EXISTS (SELECT 1 FROM @undo AS u
                                    WHERE u.PeriodKey = @uPk AND u.Id = @uId AND u.RowCnt = @uRowCnt AND u.MaxVersion = @uMaxVersion)
                    BEGIN
                        COMMIT;
                        SET @undoKept = @undoKept + 1;
                        DELETE FROM @undo WHERE PeriodKey = @uPk AND Id = @uId;
                        CONTINUE;
                    END;

                    -- The rows in parts by the largest of their numbers of cells and styles.
                    DELETE @uRows;
                    INSERT @uRows (Part, Id)
                    SELECT (SUM(CAST(n.Keys AS bigint)) OVER (ORDER BY n.Id ROWS UNBOUNDED PRECEDING) - 1) / @uMost, n.Id
                    FROM (SELECT r.Id, (SELECT MAX(x.Keys)
                                          FROM (SELECT 1 AS Keys
                                                UNION ALL
                                                SELECT COUNT(*) FROM doc.CellValue AS c WITH (FORCESEEK (PK_CellValue (PeriodKey, TableRowId)))
                                                 WHERE c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id
                                                UNION ALL
                                                SELECT COUNT(*) FROM doc.CellStyle AS s WITH (FORCESEEK (PK_CellStyle (PeriodKey, TableRowId)))
                                                 WHERE s.PeriodKey = r.PeriodKey AND s.TableRowId = r.Id) AS x) AS Keys
                            FROM doc.TableRow AS r WITH (FORCESEEK (UQ_TableRow_Key (PeriodKey, TableInstanceId)))
                           WHERE r.PeriodKey = @uPk AND r.TableInstanceId = @uId) AS n
                    OPTION (MAXDOP 1, LOOP JOIN);

                    -- Debt «ar»: the instance's restored styles/overrides go too — only those with an identical
                    -- twin in arc.* (the archive is whole here), so nothing is lost.
                    SELECT @uPart = 0, @uParts = MAX(Part), @uCells = 0 FROM @uRows;
                    WHILE @uPart <= @uParts
                    BEGIN
                        DELETE s
                        FROM @uRows AS k
                        JOIN doc.CellStyle AS s WITH (ROWLOCK, FORCESEEK (PK_CellStyle (PeriodKey, TableRowId))) ON s.PeriodKey = @uPk AND s.TableRowId = k.Id
                        WHERE k.Part = @uPart
                          AND EXISTS (SELECT 1 FROM arc.CellStyle AS a
                                       WHERE a.PeriodKey = s.PeriodKey AND a.TableRowId = s.TableRowId
                                         AND a.ColumnDefId = s.ColumnDefId
                                         AND EXISTS (SELECT a.BackgroundHex, a.ForegroundHex, a.IsBold, a.UpdatedAt,
                                                            a.UpdatedByUserId
                                                     INTERSECT
                                                     SELECT s.BackgroundHex, s.ForegroundHex, s.IsBold, s.UpdatedAt,
                                                            s.UpdatedByUserId))
                        OPTION (RECOMPILE);
                        SET @uPart = @uPart + 1;
                    END;

                    SET @uDone = @uMost;
                    WHILE @uDone = @uMost
                    BEGIN
                        DELETE TOP (@uMost) o
                        FROM doc.CellFormulaOverride AS o WITH (ROWLOCK, FORCESEEK (IX_CellFormulaOverride_Instance (PeriodKey, TableInstanceId)))
                        WHERE o.PeriodKey = @uPk AND o.TableInstanceId = @uId
                          AND EXISTS (SELECT 1 FROM arc.CellFormulaOverride AS a
                                       WHERE a.PeriodKey = o.PeriodKey AND a.TableRowId = o.TableRowId
                                         AND a.ColumnDefId = o.ColumnDefId
                                         AND EXISTS (SELECT a.TableInstanceId, a.Reason COLLATE Latin1_General_BIN2,
                                                            a.SetAt, a.SetByUserId, a.SourceKind, a.BindingId
                                                     INTERSECT
                                                     SELECT o.TableInstanceId, o.Reason COLLATE Latin1_General_BIN2,
                                                            o.SetAt, o.SetByUserId, o.SourceKind, o.BindingId))
                        OPTION (RECOMPILE);
                        SET @uDone = @@ROWCOUNT;
                    END;

                    SET @uPart = 0;
                    WHILE @uPart <= @uParts
                    BEGIN
                        DELETE c
                        FROM @uRows AS k
                        JOIN doc.CellValue AS c WITH (ROWLOCK, FORCESEEK (PK_CellValue (PeriodKey, TableRowId))) ON c.PeriodKey = @uPk AND c.TableRowId = k.Id
                        WHERE k.Part = @uPart
                        OPTION (MAXDOP 1, LOOP JOIN, RECOMPILE);
                        SET @uCells = @uCells + @@ROWCOUNT;
                        SET @uPart = @uPart + 1;
                    END;

                    -- After the cells, not before: a calculation has its cells and then wants the table, so the other order would be a deadlock.
                    -- Whoever saved a cell before it was deleted here has saved the new version of the table with it.
                    IF NOT EXISTS (
                        SELECT 1
                        FROM @undo AS u
                        JOIN doc.TableInstance AS i WITH (UPDLOCK, HOLDLOCK) ON i.PeriodKey = u.PeriodKey AND i.Id = u.Id
                        WHERE u.PeriodKey = @uPk AND u.Id = @uId AND CAST(i.RowVersion AS bigint) = u.TableVersion)
                    BEGIN
                        ROLLBACK;
                        SET @undoKept = @undoKept + 1;
                        DELETE FROM @undo WHERE PeriodKey = @uPk AND Id = @uId;
                        CONTINUE;
                    END;

                    SET @undoCells = @undoCells + @uCells;

                    -- LOOP JOIN: also for the checks of the foreign keys, a scan of the cells otherwise.
                    SET @uDone = @uMost;
                    WHILE @uDone = @uMost
                    BEGIN
                        DELETE TOP (@uMost) r
                        FROM doc.TableRow AS r WITH (ROWLOCK, FORCESEEK (UQ_TableRow_Key (PeriodKey, TableInstanceId)))
                        WHERE r.PeriodKey = @uPk AND r.TableInstanceId = @uId
                        OPTION (LOOP JOIN);
                        SET @uDone = @@ROWCOUNT;
                        SET @undoRows = @undoRows + @uDone;
                    END;

                    DELETE FROM doc.TableInstance WHERE PeriodKey = @uPk AND Id = @uId;
                    SET @undoInst = @undoInst + @@ROWCOUNT;
                COMMIT;

                DELETE FROM @undo WHERE PeriodKey = @uPk AND Id = @uId;
            END;

            -- ⛔ D-12 (аудит 2026-11): відновлені частини місяця з ТОТОЖНИМ двійником в arc.* (архів тут цілий), яким
            --    уже не лишилося гарячого екземпляра тієї ж таблиці документа × копії в цьому періоді. Доти відкат
            --    Z6-01 прибирав стилі, override, комірки, рядки й екземпляри, а частини лишав сиротами в гарячих
            --    партиціях заархівованого року.
            -- F388: they are listed first, by a read without locks (a delete over the period waited for an edit of the parts of another project),
            -- and go by their ids. The list keeps the values of the archive: a part that has changed meanwhile stays.
            -- Its table cannot come back meanwhile: IsArchiving is still 1 and refuses every writer of the project.
            DECLARE @uSplit TABLE (N int IDENTITY NOT NULL PRIMARY KEY, PeriodKey int NOT NULL, Id bigint NOT NULL, RegistryEntryId int NOT NULL,
                                   DayFrom date NOT NULL, DayTo date NOT NULL, ValueNumeric decimal(34,16) NULL, MethodologyId int NULL,
                                   OutputCode nvarchar(64) COLLATE DATABASE_DEFAULT NULL, SubstanceEntryId int NULL);
            INSERT @uSplit (PeriodKey, Id, RegistryEntryId, DayFrom, DayTo, ValueNumeric, MethodologyId, OutputCode, SubstanceEntryId)
            SELECT p.PeriodKey, p.Id, a.RegistryEntryId, a.DayFrom, a.DayTo, a.ValueNumeric, a.MethodologyId, a.OutputCode, a.SubstanceEntryId
            FROM doc.CellPermitPart AS p
            JOIN arc.CellPermitPart AS a ON a.PeriodKey = p.PeriodKey AND a.DocumentId = p.DocumentId AND a.TableDefId = p.TableDefId
                                        AND (a.SheetCopyId = p.SheetCopyId OR (a.SheetCopyId IS NULL AND p.SheetCopyId IS NULL))
                                        AND a.RowKey = p.RowKey AND a.ColumnDefId = p.ColumnDefId AND a.PartNo = p.PartNo
            WHERE p.PeriodKey BETWEEN @FromPeriodKey AND @ToPeriodKey
              AND EXISTS (SELECT a.RegistryEntryId, a.DayFrom, a.DayTo, a.ValueNumeric, a.MethodologyId, a.OutputCode, a.SubstanceEntryId
                          INTERSECT SELECT p.RegistryEntryId, p.DayFrom, p.DayTo, p.ValueNumeric, p.MethodologyId, p.OutputCode, p.SubstanceEntryId)
              AND NOT EXISTS (SELECT 1 FROM doc.TableInstance AS i
                               WHERE i.PeriodKey = p.PeriodKey AND i.DocumentId = p.DocumentId
                                 AND i.TableDefId = p.TableDefId
                                 AND (i.SheetCopyId = p.SheetCopyId OR (i.SheetCopyId IS NULL AND p.SheetCopyId IS NULL)));

            SELECT @uPart = 0, @uParts = MAX(N) FROM @uSplit;
            BEGIN TRAN;
                WHILE @uPart < @uParts
                BEGIN
                    DELETE p
                    FROM @uSplit AS k
                    JOIN doc.CellPermitPart AS p WITH (ROWLOCK, FORCESEEK (PK_CellPermitPart (PeriodKey, Id))) ON p.PeriodKey = k.PeriodKey AND p.Id = k.Id
                    WHERE k.N > @uPart AND k.N <= @uPart + @uMost
                      AND EXISTS (SELECT k.RegistryEntryId, k.DayFrom, k.DayTo, k.ValueNumeric, k.MethodologyId, k.OutputCode, k.SubstanceEntryId
                                  INTERSECT SELECT p.RegistryEntryId, p.DayFrom, p.DayTo, p.ValueNumeric, p.MethodologyId, p.OutputCode, p.SubstanceEntryId)
                    OPTION (MAXDOP 1, LOOP JOIN, RECOMPILE);
                    SET @uPart = @uPart + @uMost;
                END;
            COMMIT;

            IF @undoInst > 0 OR @undoKept > 0
                SET @undoNote = N' | Часткову копію прибрано з doc.* (Z6-01): екземплярів '
                    + CAST(@undoInst AS nvarchar(20)) + N', рядків ' + CAST(@undoRows AS nvarchar(20))
                    + N', комірок ' + CAST(@undoCells AS nvarchar(20))
                    + CASE WHEN @undoKept > 0
                           THEN N'; лишено з розбіжністю: екземплярів ' + CAST(@undoKept AS nvarchar(20))
                           ELSE N'' END
                    + N'.';
        END TRY
        BEGIN CATCH
            IF @@TRANCOUNT > 0 ROLLBACK;
            SET @undoFailed = 1;
            SET @undoNote = N' | Прибрати часткову копію з doc.* не вдалося (Z6-01): '
                + LEFT(ERROR_MESSAGE(), 400)
                + N'. IsArchiving лишено 1 — повторіть розархівацію.';
        END CATCH;

        -- F-11: повернені результати знімка — та сама порядкова звірка, що в `usp_ArchiveYear` (архів тут цілий, маркер
        --    на місці): прибирається лише рядок із тотожним двійником в arc.*. Окремо від Z6-01 і без впливу на
        --    IsArchiving: гаряча копія з маркером читачам невидима (`arc.v_CalcResultEff`), правок вона не блокує.
        BEGIN TRY
            EXEC arc.usp_PurgeArchivedCalcResults @FromPeriodKey = @FromPeriodKey, @ToPeriodKey = @ToPeriodKey;
        END TRY
        BEGIN CATCH
            IF @@TRANCOUNT > 0 ROLLBACK;
            SET @undoNote = @undoNote + N' | Повернені результати розрахунку лишено в calc.* (F-11): '
                + LEFT(ERROR_MESSAGE(), 300);
        END CATCH;

        UPDATE itg.ArchiveRun
           SET Status = N'Failed', FinishedAt = SYSUTCDATETIME(),
               ErrorMessage = LEFT(@errMessage + @undoNote, 2000)
         WHERE Id IN (SELECT RunId FROM @Runs);

        -- ⚠ Не прибрали часткову копію — правки лишаються заблокованими
        --    (`EditRules`: `ArchivingInProgress`), доки повтор не доведе повернення.
        IF @undoFailed = 0
            UPDATE doc.Project SET IsArchiving = 0 WHERE Id IN (SELECT ProjectId FROM @Runs);
        EXEC sp_releaseapplock @Resource = N'arc.transfer', @LockOwner = 'Session';
        THROW;
    END CATCH;

    EXEC sp_releaseapplock @Resource = N'arc.transfer', @LockOwner = 'Session';
END;
GO
