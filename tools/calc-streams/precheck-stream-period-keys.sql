-- tools/calc-streams/precheck-stream-period-keys.sql
-- ✎ project-window (план 12.12, етап 4b, §7.2): чи зрушать місяці (PeriodKey) чинних рядків потоків, коли місяць рядка
-- рахуватиметься за місцевим часом ПОЧАТКУ події (колонка діапазону), а не за колонкою дати. ЛИШЕ ЧИТАННЯ: жодного
-- INSERT/UPDATE/DELETE/DDL, тимчасових таблиць теж немає.
-- Запуск: sqlcmd -S <сервер> -E -d <база> -I -b -f i:65001 -i precheck-stream-period-keys.sql
--
-- Нове правило діє лише на проєктах зі doc.Project.StreamEnforcement = 1, тож до ввімкнення нічого не зсувається. Звіт
-- запускають ПЕРЕД увімкненням: рядок, чий збережений місяць не дорівнює місяцю початку, після ввімкнення лишився б у
-- старому місяці, доки не зміниться в джерелі (синхронізація не переписує рядок без змін), — такі рядки потребують
-- разового перенесення ключів із перерахунком обох місяців.
--
-- Місцевий початок події береться зі збережених значень рядка (ValuesJson): колонка діапазону потоку
-- (calc.CalcSubject.RangeColumn, без неї — StartTime), яку синхронізація вже зберегла в місцевому часі проєкту.
--
-- Набори результатів:
--   1. Потоки: рядків усього; ShiftedRows — збережений місяць не дорівнює місяцю початку; RowsWithoutStart — початок у
--      значеннях рядка не знайдено (немає колонки діапазону чи значення не дата) — такі рядки звіт оцінити не може.
--      ShiftedRows = 0 і RowsWithoutStart = 0 в усіх потоках проєкту → перенесення ключів не потрібне.
--   2. Зсуви: потік, збережений місяць → місяць початку, скільки рядків, стан обох місяців (calc.CalcSubjectPeriod.Status;
--      NULL — місяць ще не рахувався), проєкти-власники обох місяців (calc.fn_StreamOwner; NULL — власника немає).
SET NOCOUNT ON;
SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

-- 1. Потоки
WITH Keyed AS (
    SELECT r.CalcSubjectId, r.PeriodKey,
           (YEAR(v.LocalStart) * 100) + MONTH(v.LocalStart) AS StartPeriodKey
      FROM calc.CalcSubjectSourceRow AS r
      JOIN calc.CalcSubject AS s ON s.Id = r.CalcSubjectId
     OUTER APPLY (SELECT TOP (1) TRY_CONVERT(datetime2(3), JSON_VALUE(j.[value], N'$."$date"'), 126) AS LocalStart
                    FROM OPENJSON(CASE WHEN ISJSON(r.ValuesJson) = 1 THEN r.ValuesJson ELSE N'{}' END) AS j
                   WHERE j.[type] = 5
                     AND UPPER(j.[key] COLLATE DATABASE_DEFAULT) = UPPER(COALESCE(s.RangeColumn, N'StartTime'))) AS v
     WHERE s.SourceEntityId IS NOT NULL
)
SELECT s.Code AS StreamCode, s.IsActive AS StreamIsActive, s.DateColumn, COALESCE(s.RangeColumn, N'StartTime') AS RangeColumn,
       COUNT(*) AS [Rows],
       SUM(CASE WHEN k.StartPeriodKey IS NOT NULL AND k.StartPeriodKey <> k.PeriodKey THEN 1 ELSE 0 END) AS ShiftedRows,
       SUM(CASE WHEN k.StartPeriodKey IS NULL THEN 1 ELSE 0 END) AS RowsWithoutStart,
       (SELECT COUNT(*)
          FROM calc.CalcSubjectProject AS l
          JOIN doc.Project AS p ON p.Id = l.ProjectId
         WHERE l.CalcSubjectId = s.Id AND p.StreamEnforcement = 1) AS EnforcedProjects
  FROM Keyed AS k
  JOIN calc.CalcSubject AS s ON s.Id = k.CalcSubjectId
 GROUP BY s.Id, s.Code, s.IsActive, s.DateColumn, s.RangeColumn
 ORDER BY s.Code;

-- 2. Зсуви
WITH Keyed AS (
    SELECT r.CalcSubjectId, r.PeriodKey, r.SourceTime,
           (YEAR(v.LocalStart) * 100) + MONTH(v.LocalStart) AS StartPeriodKey
      FROM calc.CalcSubjectSourceRow AS r
      JOIN calc.CalcSubject AS s ON s.Id = r.CalcSubjectId
     OUTER APPLY (SELECT TOP (1) TRY_CONVERT(datetime2(3), JSON_VALUE(j.[value], N'$."$date"'), 126) AS LocalStart
                    FROM OPENJSON(CASE WHEN ISJSON(r.ValuesJson) = 1 THEN r.ValuesJson ELSE N'{}' END) AS j
                   WHERE j.[type] = 5
                     AND UPPER(j.[key] COLLATE DATABASE_DEFAULT) = UPPER(COALESCE(s.RangeColumn, N'StartTime'))) AS v
     WHERE s.SourceEntityId IS NOT NULL
), Shifted AS (
    SELECT k.CalcSubjectId, k.PeriodKey, k.StartPeriodKey, COUNT(*) AS [Rows],
           MIN(k.SourceTime) AS FirstSourceTime, MAX(k.SourceTime) AS LastSourceTime
      FROM Keyed AS k
     WHERE k.StartPeriodKey <> k.PeriodKey
     GROUP BY k.CalcSubjectId, k.PeriodKey, k.StartPeriodKey
)
SELECT s.Code AS StreamCode, x.PeriodKey, x.StartPeriodKey, x.[Rows], x.FirstSourceTime, x.LastSourceTime,
       stored.Status AS PeriodStatus, target.Status AS StartPeriodStatus,
       storedOwner.Code AS PeriodOwner, targetOwner.Code AS StartPeriodOwner, targetOwner.StreamEnforcement AS StartPeriodOwnerEnforcement
  FROM Shifted AS x
  JOIN calc.CalcSubject AS s ON s.Id = x.CalcSubjectId
  LEFT JOIN calc.CalcSubjectPeriod AS stored ON stored.CalcSubjectId = x.CalcSubjectId AND stored.PeriodKey = x.PeriodKey
  LEFT JOIN calc.CalcSubjectPeriod AS target ON target.CalcSubjectId = x.CalcSubjectId AND target.PeriodKey = x.StartPeriodKey
  LEFT JOIN doc.Project AS storedOwner ON storedOwner.Id = calc.fn_StreamOwner(x.CalcSubjectId, x.PeriodKey)
  LEFT JOIN doc.Project AS targetOwner ON targetOwner.Id = calc.fn_StreamOwner(x.CalcSubjectId, x.StartPeriodKey)
 ORDER BY s.Code, x.PeriodKey, x.StartPeriodKey;
