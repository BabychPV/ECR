-- tools/e2e/window-streams-seed.sql
-- project-window (етап 4): вигадані дані потоків для src/Ecr.Web/e2e/projectWindowStreams.spec.ts — три екрани вікна проєкту:
-- «Повернути в роботу» (§7.6), «Правила потоків PI» (§7.3) і перегляд остаточного видалення проєкту (§7.8).
--
-- ⛔ Лише ТИМЧАСОВА база стенда (tools/e2e-stand.ps1): продуктовий сід не змінюється, тестових ендпоінтів у продукті
-- немає. Потоки й суб'єкти створює адміністратор (каталог потоків, flert-provision), а погоджені місяці, рядки й
-- розбіжності дає синк із PI, якого на стенді немає, — тому дані кладуться сирим SQL.
-- ⛔ Правило власника 10.12: жодних реальних факелів, формул, констант чи значень — усе вигадане (E2E_*, F-1/F-2).
-- ⚠ Сторож: без позначки Ecr_E2E_Temp на базі скрипт зупиняється — чужу базу він не чіпає.
--
-- Змінна sqlcmd ОДНА: $(Tag) — унікальний суфікс прогону (лише літери й цифри). Сценарій обирає НЕ змінна, а те, які проєкти
-- специфікація вже створила через API (клон проєкту стенда — із грантом власника для e2e-admin):
--   E2EWR$(Tag)                 — «Повернути в роботу»: суб'єкт E2E_WSR_$(Tag) з ПОГОДЖЕНИМ січнем поточного року. Клон
--                                 проєкту стенда припадає на НАСТУПНИЙ рік (клон = +1 рік), а повернення вимагає відкритого
--                                 вікна проєкту-власника «зараз», тому дати ЦЬОГО клону (лише його) зсуваються на поточний рік.
--   E2EWV$(Tag)A + E2EWV$(Tag)B — порушення правила «один потік — один об'єкт»: потік E2E_WSV_$(Tag), прив'язаний до ОБОХ
--                                 проєктів; їхні дати однакові (два клони одного проєкту) — перетин.
--   E2EWP$(Tag)                 — перегляд видалення: проєкт — власник місяців недовідкового потоку E2E_WSP_$(Tag): 2 рядки,
--                                 1 запуск, 2 результати, 1 розбіжність, 1 місяць — ПОГОДЖЕНИЙ, 1 запис року проєкту-джерела.
-- Жодного з цих проєктів немає — помилка (специфікація забула створити проєкт або передала інший Tag).
SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET XACT_ABORT ON;

IF NOT EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 0 AND name = N'Ecr_E2E_Temp')
    THROW 50556, 'window-streams-seed: the database is not an e2e stand database (no Ecr_E2E_Temp mark)', 1;

DECLARE @reopenProject int = (SELECT Id FROM doc.Project WHERE Code = N'E2EWR$(Tag)');
DECLARE @violationA int = (SELECT Id FROM doc.Project WHERE Code = N'E2EWV$(Tag)A');
DECLARE @violationB int = (SELECT Id FROM doc.Project WHERE Code = N'E2EWV$(Tag)B');
DECLARE @purgeProject int = (SELECT Id FROM doc.Project WHERE Code = N'E2EWP$(Tag)');

IF @reopenProject IS NULL AND @purgeProject IS NULL AND (@violationA IS NULL OR @violationB IS NULL)
    THROW 50556, 'window-streams-seed: no project of this Tag (E2EWR / E2EWV..A + E2EWV..B / E2EWP) - create it through the API first', 1;

BEGIN TRANSACTION;

DECLARE @user int = (SELECT MIN(Id) FROM sec.[User]);
DECLARE @kg int = (SELECT Id FROM uom.Unit WHERE Code = N'kg');
IF @kg IS NULL THROW 50556, 'window-streams-seed: unit kg not found', 1;

-- Спільне для всіх сценаріїв: вигадане джерело (недосяжне) і методологія з опублікованою версією — як у flaring-seed.sql.
INSERT INTO ext.DataSource (Code, NameL10n, Transport, Endpoint, SecretName)
VALUES (N'E2E_WS_SRC_$(Tag)', N'{"en":"E2E window streams source"}', 2, N'e2e-unreachable', N'e2e-window-streams-none');
DECLARE @source int = SCOPE_IDENTITY();

INSERT INTO calc.Methodology (Code, NameL10n) VALUES (N'E2E_WS_$(Tag)', N'{"en":"E2E window streams"}');
DECLARE @methodology int = SCOPE_IDENTITY();

INSERT INTO calc.MethodologyVersion (MethodologyId, Version, Level, Status, CreatedAt, CreatedByUserId, PublishedAt, EffectiveFrom, ChangeReason)
VALUES (@methodology, N'1.0.0', 0, 1, SYSUTCDATETIME(), @user, SYSUTCDATETIME(), '2020-01-01', N'e2e');
DECLARE @version int = SCOPE_IDENTITY();

-- Штамп складу без довідників = SHA-256 порожнього рядка (CalcSubjectStore.Stamp): «свіжий», прохід штампів місяць не чіпає.
DECLARE @fresh nvarchar(64) = LOWER(CONVERT(varchar(64), HASHBYTES('SHA2_256', ''), 2));
DECLARE @now datetime2(3) = SYSUTCDATETIME();

-- ── «Повернути в роботу» (§7.6) ──────────────────────────────────────────────────────────────────────────────────────────
IF @reopenProject IS NOT NULL
BEGIN
    DECLARE @year int = YEAR(@now);
    DECLARE @reopenKey int = @year * 100 + 1;

    -- Вікно проєкту-власника має бути відкрите «зараз»: рік клону → поточний; 31 день після кінця — запас на межу року.
    UPDATE doc.Project
       SET PeriodStart = DATEFROMPARTS(@year, 1, 1), PeriodEnd = DATEFROMPARTS(@year, 12, 31), [Year] = @year, WindowOffsetDays = 31
     WHERE Id = @reopenProject;

    INSERT INTO calc.CalcSubject (Code, Name, DataSourceId, SourceQuery, RowKeyColumns, DateColumn, MethodologyId, Grain, IsActive)
    VALUES (N'E2E_WSR_$(Tag)', N'E2E window reopen $(Tag)', @source, N'SELECT 1 AS Flare', N'Flare', NULL, @methodology, 1, 1);
    DECLARE @reopenSubject int = SCOPE_IDENTITY();

    -- Єдина прив'язка: власник кожного місяця року — цей проєкт (StreamOwner).
    INSERT INTO calc.CalcSubjectProject (CalcSubjectId, ProjectId, OffsetBeforeDays, OffsetAfterDays)
    VALUES (@reopenSubject, @reopenProject, 0, 0);

    INSERT INTO calc.CalculationRun (PeriodKey, TriggeredByUserId, Status, StartedAt, FinishedAt, CalcSubjectId)
    VALUES (@reopenKey, @user, N'Current', DATEADD(MINUTE, -5, @now), @now, @reopenSubject);
    DECLARE @reopenRun bigint = SCOPE_IDENTITY();

    INSERT INTO calc.CalculationResult (Id, PeriodKey, CalculationRunId, MethodologyVersionId, SourceRowKey, OutputCode, Value, UnitId, Kind, CalcSubjectId)
    SELECT NEXT VALUE FOR calc.CalculationResultSeq, @reopenKey, @reopenRun, @version, v.RowKey, N'CO2', v.Value, @kg, 0, @reopenSubject
      FROM (VALUES (N'F-1', CAST(1100 AS decimal(28, 10))), (N'F-2', CAST(870.75 AS decimal(28, 10)))) AS v (RowKey, Value);

    INSERT INTO calc.CalcSubjectPeriod (CalcSubjectId, PeriodKey, Status, LastRunId, SourceRows, ResultRows, CompositionStamp, CalculatedAt, ApprovedAt, ApprovedByUserId)
    VALUES (@reopenSubject, @reopenKey, 1, @reopenRun, 2, 2, @fresh, DATEADD(MINUTE, -5, @now), @now, @user);
END;

-- ── Порушення правила «один потік — один об'єкт» (§7.3) ─────────────────────────────────────────────────────────────────────
IF @violationA IS NOT NULL AND @violationB IS NOT NULL
BEGIN
    -- Перевірка правила бачить лише ПОТОКИ (SourceEntityId), крім довідкових: потік має методологію — недовідковий.
    INSERT INTO ext.SourceEntity (DataSourceId, Code, DisplayName, EntityPath, IsActive, SourceKind, OnMissingInSource, ValidToInclusive, Kind)
    VALUES (@source, N'E2E_WS_VIEW_$(Tag)', N'E2E window streams view', NULL, 0, 0, 0, 0, 4); -- Kind 4 = TemplateView
    DECLARE @entity int = SCOPE_IDENTITY();

    -- IsActive = 0: фонові задачі (синк, прохід штампів) потік не чіпають; правило неактивність не враховує.
    INSERT INTO calc.CalcSubject (Code, Name, DataSourceId, SourceQuery, RowKeyColumns, DateColumn, MethodologyId, Grain, IsActive, SourceEntityId, EventIdColumn)
    VALUES (N'E2E_WSV_$(Tag)', N'E2E window violation $(Tag)', @source, N'', N'EventId', NULL, @methodology, 1, 0, @entity, N'EventId');
    DECLARE @violationSubject int = SCOPE_IDENTITY();

    INSERT INTO calc.CalcSubjectProject (CalcSubjectId, ProjectId, OffsetBeforeDays, OffsetAfterDays)
    VALUES (@violationSubject, @violationA, 0, 0), (@violationSubject, @violationB, 0, 0);
END;

-- ── Перегляд остаточного видалення проєкту (§7.8) ───────────────────────────────────────────────────────────────────────
IF @purgeProject IS NOT NULL
BEGIN
    DECLARE @purgeStart date, @purgeEnd date, @purgeYear smallint;
    SELECT @purgeStart = PeriodStart, @purgeEnd = PeriodEnd, @purgeYear = COALESCE([Year], YEAR(PeriodStart))
      FROM doc.Project WHERE Id = @purgeProject;

    -- Місяць проєкту: перший, чий ПЕРШИЙ день лежить у датах проєкту (StreamOwner).
    DECLARE @month date = DATEFROMPARTS(YEAR(@purgeStart), MONTH(@purgeStart), 1);
    IF @month < @purgeStart SET @month = DATEADD(MONTH, 1, @month);
    IF @month > @purgeEnd THROW 50556, 'window-streams-seed: the purge project has no whole month start inside its dates', 1;
    DECLARE @purgeKey int = YEAR(@month) * 100 + MONTH(@month);
    DECLARE @eventTime datetime2(3) = DATEADD(HOUR, 10, CAST(DATEADD(DAY, 4, @month) AS datetime2(3)));

    INSERT INTO calc.CalcSubject (Code, Name, DataSourceId, SourceQuery, RowKeyColumns, DateColumn, MethodologyId, Grain, IsActive)
    VALUES (N'E2E_WSP_$(Tag)', N'E2E window purge $(Tag)', @source, N'SELECT 1 AS Flare', N'Flare', NULL, @methodology, 1, 0);
    DECLARE @purgeSubject int = SCOPE_IDENTITY();

    INSERT INTO calc.CalcSubjectProject (CalcSubjectId, ProjectId, OffsetBeforeDays, OffsetAfterDays)
    VALUES (@purgeSubject, @purgeProject, 0, 0);

    INSERT INTO calc.CalcSubjectSourceProject (CalcSubjectId, [Year], ProjectId)
    VALUES (@purgeSubject, @purgeYear, @purgeProject);

    INSERT INTO calc.CalcSubjectSourceRow (CalcSubjectId, RowKey, EventId, PeriodKey, SourceTime, RowDate, LocalDate, ModifiedAt, SyncedAt, ValuesJson, ValuesHash)
    VALUES
        (@purgeSubject, N'F-1', N'F-1', @purgeKey, @eventTime, NULL, NULL, NULL, @now, N'{"Flare":"F-1","Volume":10}', REPLICATE('a', 64)),
        (@purgeSubject, N'F-2', N'F-2', @purgeKey, DATEADD(DAY, 1, @eventTime), NULL, NULL, NULL, @now, N'{"Flare":"F-2","Volume":5}', REPLICATE('b', 64));

    INSERT INTO calc.CalculationRun (PeriodKey, TriggeredByUserId, Status, StartedAt, FinishedAt, CalcSubjectId)
    VALUES (@purgeKey, @user, N'Current', DATEADD(MINUTE, -5, @now), @now, @purgeSubject);
    DECLARE @purgeRun bigint = SCOPE_IDENTITY();

    INSERT INTO calc.CalculationResult (Id, PeriodKey, CalculationRunId, MethodologyVersionId, SourceRowKey, OutputCode, Value, UnitId, Kind, CalcSubjectId)
    SELECT NEXT VALUE FOR calc.CalculationResultSeq, @purgeKey, @purgeRun, @version, v.RowKey, N'CO2', v.Value, @kg, 0, @purgeSubject
      FROM (VALUES (N'F-1', CAST(20 AS decimal(28, 10))), (N'F-2', CAST(10 AS decimal(28, 10)))) AS v (RowKey, Value);

    INSERT INTO calc.CalcSubjectIssue (CalcSubjectId, PeriodKey, RowKey, Kind, DetectedAt, ResolvedAt, Details)
    VALUES (@purgeSubject, @purgeKey, N'F-1', N'SourceChangedAfterApproval', @now, NULL, NULL);

    -- ОДИН місяць, і він ПОГОДЖЕНИЙ: перегляд показує окремий рядок «погоджені місяці потоків: 1». Погоджений місяць фонові
    -- проходи не перераховують — кількості в перегляді не «попливуть».
    INSERT INTO calc.CalcSubjectPeriod (CalcSubjectId, PeriodKey, Status, LastRunId, SourceRows, ResultRows, CompositionStamp, CalculatedAt, ApprovedAt, ApprovedByUserId)
    VALUES (@purgeSubject, @purgeKey, 1, @purgeRun, 2, 2, @fresh, DATEADD(MINUTE, -5, @now), @now, @user);
END;

COMMIT;
