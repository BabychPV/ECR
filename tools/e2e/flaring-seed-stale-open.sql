-- tools/e2e/flaring-seed-stale-open.sql
-- fx-low-followups-1312 (AC-2): ДОДАТОК до flaring-seed.sql — ВІДКРИТИЙ період 202611 із застарілим штампом складу
-- (позначка «склад змінено», «Погодити» вимкнено). Запускається ПІСЛЯ flaring-seed.sql з тим самим $(Tag).
-- ⛔ Лише ТИМЧАСОВА база стенда (позначка Ecr_E2E_Temp); дані вигадані.
SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET XACT_ABORT ON;

IF NOT EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 0 AND name = N'Ecr_E2E_Temp')
    THROW 50555, 'flaring-seed-stale-open: the database is not an e2e stand database (no Ecr_E2E_Temp mark)', 1;

BEGIN TRANSACTION;

DECLARE @subject int = (SELECT Id FROM calc.CalcSubject WHERE Code = N'E2E_FLARE_$(Tag)');
IF @subject IS NULL THROW 50555, 'flaring-seed-stale-open: run flaring-seed.sql first', 1;
DECLARE @user int = (SELECT MIN(Id) FROM sec.[User]);
DECLARE @kg int = (SELECT Id FROM uom.Unit WHERE Code = N'kg');
DECLARE @version int = (SELECT TOP 1 v.Id FROM calc.MethodologyVersion v JOIN calc.CalcSubject s ON s.MethodologyId = v.MethodologyId WHERE s.Id = @subject);
-- Поточний формат s3 (64 символи), інша частина значень — «склад змінено» (як 202609 у flaring-seed.sql).
DECLARE @stale nvarchar(64) = N's3' + REPLICATE(N'0', 16) + REPLICATE(N'e', 46);

DECLARE @run bigint;
INSERT INTO calc.CalculationRun (PeriodKey, TriggeredByUserId, Status, StartedAt, FinishedAt, CalcSubjectId)
VALUES (202611, @user, N'Current', DATEADD(DAY, -2, SYSUTCDATETIME()), DATEADD(DAY, -2, SYSUTCDATETIME()), @subject);
SET @run = SCOPE_IDENTITY();
INSERT INTO calc.CalculationResult (Id, PeriodKey, CalculationRunId, MethodologyVersionId, SourceRowKey, OutputCode, Value, UnitId, Kind, CalcSubjectId)
VALUES (NEXT VALUE FOR calc.CalculationResultSeq, 202611, @run, @version, N'F-1', N'CO2', CAST(500 AS decimal(28, 10)), @kg, 0, @subject);
INSERT INTO calc.CalcSubjectPeriod (CalcSubjectId, PeriodKey, Status, LastRunId, SourceRows, ResultRows, CompositionStamp, CalculatedAt, ApprovedAt, ApprovedByUserId)
VALUES (@subject, 202611, 0, @run, 1, 1, @stale, DATEADD(DAY, -2, SYSUTCDATETIME()), NULL, NULL);

COMMIT;
