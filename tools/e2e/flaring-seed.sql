-- tools/e2e/flaring-seed.sql
-- integ-flert-ui (L3): вигаданий розрахунок без документа для src/Ecr.Web/e2e/flaring.spec.ts — суб'єкт, два періоди
-- (відкритий і погоджений), їхні актуальні прогони й результати.
--
-- ⛔ Лише ТИМЧАСОВА база стенда (tools/e2e-stand.ps1): продуктовий сід не змінюється, тестових ендпоінтів у продукті
-- немає. API суб'єктів лише читає, рахує й погоджує; створює суб'єкт адміністратор (flert-provision), тому дані — сирим SQL.
-- ⛔ Правило власника 10.12: жодних реальних факелів, формул, констант чи значень — усе вигадане (E2E_*, F-1/F-2).
-- ⚠ Сторож: без позначки Ecr_E2E_Temp на базі скрипт зупиняється — чужу базу він не чіпає.
--
-- Змінна sqlcmd: $(Tag) — унікальний суфікс прогону (лише літери й цифри). Періоди 202610 (Open, свіжий штамп складу —
-- прохід штампів його не чіпає) і 202609 (Approved, штамп застарів — екран каже «склад змінено після погодження»).
SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET XACT_ABORT ON;

IF NOT EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 0 AND name = N'Ecr_E2E_Temp')
    THROW 50555, 'flaring-seed: the database is not an e2e stand database (no Ecr_E2E_Temp mark)', 1;

BEGIN TRANSACTION;

DECLARE @user int = (SELECT MIN(Id) FROM sec.[User]);
DECLARE @kg int = (SELECT Id FROM uom.Unit WHERE Code = N'kg');
IF @kg IS NULL THROW 50555, 'flaring-seed: unit kg not found', 1;

INSERT INTO ext.DataSource (Code, NameL10n, Transport, Endpoint, SecretName)
VALUES (N'E2E_FLR_SRC_$(Tag)', N'{"en":"E2E flaring source"}', 2, N'e2e-unreachable', N'e2e-flaring-none'); -- непорожнє: /data-sources читає секрет за іменем
DECLARE @source int = SCOPE_IDENTITY();

INSERT INTO calc.Methodology (Code, NameL10n) VALUES (N'E2E_FLR_$(Tag)', N'{"en":"E2E flaring"}');
DECLARE @methodology int = SCOPE_IDENTITY();

INSERT INTO calc.MethodologyVersion (MethodologyId, Version, Level, Status, CreatedAt, CreatedByUserId, PublishedAt, EffectiveFrom, ChangeReason)
VALUES (@methodology, N'1.0.0', 0, 1, SYSUTCDATETIME(), @user, SYSUTCDATETIME(), '2026-01-01', N'e2e');
DECLARE @version int = SCOPE_IDENTITY();

INSERT INTO calc.CalcSubject (Code, Name, DataSourceId, SourceQuery, RowKeyColumns, DateColumn, MethodologyId, Grain, IsActive)
VALUES (N'E2E_FLARE_$(Tag)', N'E2E flare $(Tag)', @source, N'SELECT 1 AS Flare', N'Flare', NULL, @methodology, 1, 1);
DECLARE @subject int = SCOPE_IDENTITY();

-- Штамп складу без довідників = SHA-256 порожнього рядка (CalcSubjectStore.Stamp) — «свіжий» для відкритого періоду.
DECLARE @fresh nvarchar(64) = LOWER(CONVERT(varchar(64), HASHBYTES('SHA2_256', ''), 2));

-- ✎ integ-calc-pi-4 (після #1111): штамп старого формату без змін входів після прогону — «вихідна точка», а не «склад змінено».
-- ✎ fx-e2e-b63 (після #1115, CalcSubjectInputStamp): поточний формат — s3 і РІВНО 64 символи (s3 + 12 «момент затвердження» +
-- 4 «кількість частин» + 46 значень). Короткий 's2-e2e-stale' тепер «невідомий формат» (Legacy): входів після прогону не змінено
-- — прохід ставить вихідну точку, позначки немає. «Склад змінено» = той самий формат, ІНША частина значень.
DECLARE @stale nvarchar(64) = N's3' + REPLICATE(N'0', 16) + REPLICATE(N'e', 46);

DECLARE @open bigint, @approved bigint;
INSERT INTO calc.CalculationRun (PeriodKey, TriggeredByUserId, Status, StartedAt, FinishedAt, CalcSubjectId)
VALUES (202610, @user, N'Current', DATEADD(MINUTE, -5, SYSUTCDATETIME()), SYSUTCDATETIME(), @subject);
SET @open = SCOPE_IDENTITY();
INSERT INTO calc.CalculationRun (PeriodKey, TriggeredByUserId, Status, StartedAt, FinishedAt, CalcSubjectId)
VALUES (202609, @user, N'Current', DATEADD(DAY, -30, SYSUTCDATETIME()), DATEADD(DAY, -30, SYSUTCDATETIME()), @subject);
SET @approved = SCOPE_IDENTITY();

INSERT INTO calc.CalculationResult (Id, PeriodKey, CalculationRunId, MethodologyVersionId, SourceRowKey, OutputCode, Value, UnitId, Kind, CalcSubjectId)
SELECT NEXT VALUE FOR calc.CalculationResultSeq, v.PeriodKey, v.RunId, @version, v.RowKey, v.OutputCode, v.Value, @kg, 0, @subject
  FROM (VALUES
    (202610, @open, N'F-1', N'CO2', CAST(1250.5 AS decimal(28, 10))),
    (202610, @open, N'F-1', N'CH4', CAST(3.25 AS decimal(28, 10))),
    (202610, @open, N'F-2', N'CO2', CAST(980 AS decimal(28, 10))),
    (202610, @open, N'F-2', N'CH4', CAST(2.5 AS decimal(28, 10))),
    (202609, @approved, N'F-1', N'CO2', CAST(1100 AS decimal(28, 10))),
    (202609, @approved, N'F-2', N'CO2', CAST(870.75 AS decimal(28, 10)))
       ) AS v (PeriodKey, RunId, RowKey, OutputCode, Value);

INSERT INTO calc.CalcSubjectPeriod (CalcSubjectId, PeriodKey, Status, LastRunId, SourceRows, ResultRows, CompositionStamp, CalculatedAt, ApprovedAt, ApprovedByUserId)
VALUES
    (@subject, 202610, 0, @open, 2, 4, @fresh, SYSUTCDATETIME(), NULL, NULL),
    (@subject, 202609, 1, @approved, 2, 2, @stale, DATEADD(DAY, -30, SYSUTCDATETIME()), DATEADD(DAY, -29, SYSUTCDATETIME()), @user);

COMMIT;
