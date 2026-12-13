-- tools/calc-streams/precheck-stream-enforcement.sql
-- ✎ project-window (план 12.12, етап 4, §7.3): перед-перевірка чинних даних перед увімкненням правила «один потік — один
-- об'єкт» на проєкті (doc.Project.StreamEnforcement = 1). ЛИШЕ ЧИТАННЯ: жодного INSERT/UPDATE/DELETE/DDL, тимчасових
-- таблиць теж немає. Запуск: sqlcmd -S <сервер> -E -d <база> -I -b -f i:65001 -i precheck-stream-enforcement.sql
--
-- Набори результатів:
--   1. Порушення: потік (крім довідкового) прив'язано до двох проєктів, чиї дати PeriodStart…PeriodEnd перетинаються
--      або які стоять у різних часових поясах. Порівнюються ЛИШЕ дати проєктів — без зміщень вікна і зміщень прив'язки.
--   2. Проєкти з прив'язками потоків: скільки порушень зачіпає проєкт. Violations = 0 → правило на проєкті можна вмикати.
--   3. Прив'язки із заповненим фільтром об'єкта (calc.CalcSubjectProjectFilter) — рішення 13-A: фільтр буде прибрано,
--      кожен такий рядок треба розібрати до того.
--   4. Місяці зі збереженими рядками потоку, які не мають єдиного проєкту-власника (calc.fn_StreamOwner = NULL): або
--      жодна прив'язка не накриває перший день місяця, або накривають кілька.
--
-- Довідковий потік — без методології потоку і без методологій у правилах рядка (рядки не рахуються): на нього правило
-- не діє, у наборах 1–2 його немає.
SET NOCOUNT ON;
SET TRANSACTION ISOLATION LEVEL READ COMMITTED;

-- 1. Порушення
WITH Bound AS (
    SELECT s.Id AS CalcSubjectId, s.Code AS StreamCode, s.IsActive AS StreamIsActive,
           p.Id AS ProjectId, p.Code AS ProjectCode, p.PeriodStart, p.PeriodEnd, p.TimeZoneId, p.Status, p.StreamEnforcement
      FROM calc.CalcSubject AS s
      JOIN calc.CalcSubjectProject AS l ON l.CalcSubjectId = s.Id
      JOIN doc.Project AS p ON p.Id = l.ProjectId
     WHERE s.SourceEntityId IS NOT NULL
       AND NOT (s.MethodologyId IS NULL
                AND NOT EXISTS (SELECT 1 FROM calc.CalcSubjectMethodologyRule AS r
                                 WHERE r.CalcSubjectId = s.Id))
)
SELECT a.StreamCode, a.StreamIsActive,
       CASE WHEN a.PeriodStart <= b.PeriodEnd AND b.PeriodStart <= a.PeriodEnd THEN N'DatesOverlap' ELSE N'TimeZonesDiffer' END AS Violation,
       a.ProjectCode AS ProjectA, a.PeriodStart AS StartA, a.PeriodEnd AS EndA, a.TimeZoneId AS TimeZoneA, a.Status AS StatusA, a.StreamEnforcement AS EnforcementA,
       b.ProjectCode AS ProjectB, b.PeriodStart AS StartB, b.PeriodEnd AS EndB, b.TimeZoneId AS TimeZoneB, b.Status AS StatusB, b.StreamEnforcement AS EnforcementB
  FROM Bound AS a
  JOIN Bound AS b ON b.CalcSubjectId = a.CalcSubjectId AND b.ProjectId > a.ProjectId
 WHERE (a.PeriodStart <= b.PeriodEnd AND b.PeriodStart <= a.PeriodEnd)
    OR a.TimeZoneId <> b.TimeZoneId
 ORDER BY a.StreamCode, a.ProjectCode, b.ProjectCode;

-- 2. Проєкти з прив'язками потоків
WITH Bound AS (
    SELECT s.Id AS CalcSubjectId, p.Id AS ProjectId, p.PeriodStart, p.PeriodEnd, p.TimeZoneId
      FROM calc.CalcSubject AS s
      JOIN calc.CalcSubjectProject AS l ON l.CalcSubjectId = s.Id
      JOIN doc.Project AS p ON p.Id = l.ProjectId
     WHERE s.SourceEntityId IS NOT NULL
       AND NOT (s.MethodologyId IS NULL
                AND NOT EXISTS (SELECT 1 FROM calc.CalcSubjectMethodologyRule AS r
                                 WHERE r.CalcSubjectId = s.Id))
)
SELECT p.Code AS ProjectCode, p.PeriodStart, p.PeriodEnd, p.TimeZoneId, p.Status, p.StreamEnforcement,
       (SELECT COUNT(*) FROM calc.CalcSubjectProject AS l WHERE l.ProjectId = p.Id) AS Streams,
       (SELECT COUNT(*)
          FROM Bound AS a
          JOIN Bound AS b ON b.CalcSubjectId = a.CalcSubjectId AND b.ProjectId <> a.ProjectId
         WHERE a.ProjectId = p.Id
           AND ((a.PeriodStart <= b.PeriodEnd AND b.PeriodStart <= a.PeriodEnd) OR a.TimeZoneId <> b.TimeZoneId)) AS Violations
  FROM doc.Project AS p
 WHERE EXISTS (SELECT 1 FROM calc.CalcSubjectProject AS l WHERE l.ProjectId = p.Id)
 ORDER BY p.Code;

-- 3. Заповнені фільтри об'єкта (13-A)
SELECT s.Code AS StreamCode, p.Code AS ProjectCode, f.Ordinal, f.[Column], f.Op, f.Value
  FROM calc.CalcSubjectProjectFilter AS f
  JOIN calc.CalcSubject AS s ON s.Id = f.CalcSubjectId
  JOIN doc.Project AS p ON p.Id = f.ProjectId
 ORDER BY s.Code, p.Code, f.Ordinal;

-- 4. Місяці з рядками без єдиного власника
SELECT s.Code AS StreamCode, m.PeriodKey, m.[Rows],
       (SELECT COUNT(*)
          FROM calc.CalcSubjectProject AS l
          JOIN doc.Project AS p ON p.Id = l.ProjectId
         WHERE l.CalcSubjectId = s.Id
           AND TRY_CONVERT(date, CONVERT(char(8), (m.PeriodKey * 100) + 1), 112) BETWEEN p.PeriodStart AND p.PeriodEnd) AS CoveringProjects
  FROM (SELECT r.CalcSubjectId, r.PeriodKey, COUNT(*) AS [Rows]
          FROM calc.CalcSubjectSourceRow AS r
         GROUP BY r.CalcSubjectId, r.PeriodKey) AS m
  JOIN calc.CalcSubject AS s ON s.Id = m.CalcSubjectId
 WHERE calc.fn_StreamOwner(m.CalcSubjectId, m.PeriodKey) IS NULL
 ORDER BY s.Code, m.PeriodKey;
