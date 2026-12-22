-- fx-methodology-substance-registry-use: months that become out of date after the backfill. Read-only. Counts only, no names.
-- Gives the same numbers before and after the upgrade, until something is recalculated.
-- Calculation subjects: an upper bound of what the first sweep queues (it skips months whose project window is closed).
WITH implicit AS (          -- what the backfill records: same rule as MethodologyImplicitRegistryUses
    SELECT x.MethodologyVersionId, x.RegistryDefId, MAX(x.BySubstance) AS BySubstance, MAX(x.ByRowFilter) AS ByRowFilter
      FROM (SELECT s.MethodologyVersionId, e.RegistryDefId, 1 AS BySubstance, 0 AS ByRowFilter
              FROM calc.MethodologySubstance AS s
              JOIN dic.RegistryEntry AS e ON e.Id = s.SubstanceEntryId
            UNION ALL
            SELECT c.MethodologyVersionId, e.RegistryDefId, 1, 0
              FROM calc.MethodologyConstant AS c
              JOIN dic.RegistryEntry AS e ON e.Id = c.SubstanceEntryId
            UNION ALL
            SELECT fv.Id, rd.Id, 0, 1
              FROM calc.Methodology AS m
              JOIN calc.MethodologyVersion AS fv ON fv.MethodologyId = m.Id
              JOIN cfg.RegistryDef AS rd ON rd.Code = LEFT(m.RowActivityFilter, CHARINDEX(N':', m.RowActivityFilter + N':') - 1)
           ) AS x
      JOIN calc.MethodologyVersion AS v ON v.Id = x.MethodologyVersionId AND v.Status IN (1, 2)
     GROUP BY x.MethodologyVersionId, x.RegistryDefId),
named AS (                  -- uses recorded before this change (named in a formula or a script)
    SELECT DISTINCT u.SourceId AS MethodologyVersionId, u.RegistryDefId
      FROM cfg.RegistryUse AS u
     WHERE u.SourceKind = 1 AND ISNULL(u.FormulaCode, N'') NOT IN (N'(substances)', N'(row filter)')),
runs AS (                   -- current run of each document month, as in StaleResultsQuery
    SELECT cr.DocumentId, cr.PeriodKey, MAX(r.Id) AS RunId
      FROM calc.CalculationResult AS cr
      JOIN calc.CalculationRun AS r ON r.Id = cr.CalculationRunId AND r.PeriodKey = cr.PeriodKey
     WHERE r.Status = N'Current' AND cr.DocumentId IS NOT NULL
     GROUP BY cr.DocumentId, cr.PeriodKey),
versions AS (
    SELECT DISTINCT x.DocumentId, x.PeriodKey, r.StartedAt, COALESCE(r.InputsAsOfUtc, r.StartedAt) AS InputsAsOf, cr.MethodologyVersionId
      FROM runs AS x
      JOIN calc.CalculationRun AS r ON r.Id = x.RunId
      JOIN calc.CalculationResult AS cr
        ON cr.CalculationRunId = x.RunId AND cr.DocumentId = x.DocumentId AND cr.PeriodKey = x.PeriodKey),
documentStale AS (          -- out of date by an implicitly used registry
    SELECT v.DocumentId, v.PeriodKey, MIN(v.StartedAt) AS StartedAt, MAX(i.BySubstance) AS BySubstance, MAX(i.ByRowFilter) AS ByRowFilter
      FROM versions AS v
      JOIN implicit AS i ON i.MethodologyVersionId = v.MethodologyVersionId
      JOIN cfg.RegistryDef AS rd ON rd.Id = i.RegistryDefId AND rd.DataChangedAt > v.InputsAsOf
     GROUP BY v.DocumentId, v.PeriodKey),
documentMonths AS (
    SELECT N'document' AS Kind,
           CASE WHEN pr.Status = 4 OR pr.IsArchiving = 1 THEN N'archived project'
                WHEN p.State = 3 THEN N'closed'
                WHEN EXISTS (SELECT 1 FROM doc.TableInstance AS ti WHERE ti.DocumentId = s.DocumentId AND ti.PeriodKey = s.PeriodKey)
                     AND NOT EXISTS (
                         SELECT 1
                           FROM doc.TableInstance AS ti
                           JOIN cfg.TableDef AS td ON td.Id = ti.TableDefId
                          WHERE ti.DocumentId = s.DocumentId AND ti.PeriodKey = s.PeriodKey
                            AND NOT EXISTS (
                                SELECT 1 FROM wf.ApprovalState AS a
                                 WHERE a.DocumentId = ti.DocumentId AND a.PeriodKey = ti.PeriodKey AND a.SheetDefId = td.SheetDefId
                                   AND (a.SheetCopyId = ti.SheetCopyId OR (a.SheetCopyId IS NULL AND ti.SheetCopyId IS NULL))
                                   AND a.Status = 2))
                    THEN N'approved'
                WHEN p.State IN (1, 2) THEN N'open'
                ELSE N'not opened yet' END AS MonthState,
           CASE WHEN EXISTS (SELECT 1 FROM versions AS v
                               JOIN named AS n ON n.MethodologyVersionId = v.MethodologyVersionId
                               JOIN cfg.RegistryDef AS rd ON rd.Id = n.RegistryDefId AND rd.DataChangedAt > v.InputsAsOf
                              WHERE v.DocumentId = s.DocumentId AND v.PeriodKey = s.PeriodKey)
                  OR EXISTS (SELECT 1 FROM aud.CellChange AS c
                              WHERE c.DocumentId = s.DocumentId AND c.PeriodKey = s.PeriodKey AND c.ChangedAt > s.StartedAt
                                AND c.Origin NOT IN (N'Recalculation', N'CalcError', N'CalcErrorResolved'))
                  OR EXISTS (SELECT 1 FROM aud.RowChange AS c
                              WHERE c.DocumentId = s.DocumentId AND c.PeriodKey = s.PeriodKey AND c.ChangedAt > s.StartedAt
                                AND c.Origin NOT IN (N'Recalculation', N'CalcError', N'CalcErrorResolved'))
                THEN 1 ELSE 0 END AS Already,
           s.BySubstance, s.ByRowFilter, s.PeriodKey
      FROM documentStale AS s
      JOIN doc.Document AS d ON d.Id = s.DocumentId
      JOIN doc.Project AS pr ON pr.Id = d.ProjectId
      LEFT JOIN doc.Period AS p ON p.ProjectId = d.ProjectId AND p.PeriodKey = s.PeriodKey),
subjectMethodologies AS (   -- own methodology of an active calculation subject and those of its rules
    SELECT s.Id AS CalcSubjectId, s.MethodologyId FROM calc.CalcSubject AS s
     WHERE s.MethodologyId IS NOT NULL AND s.IsActive = 1 AND s.DeletedAt IS NULL
    UNION
    SELECT r.CalcSubjectId, r.MethodologyId FROM calc.CalcSubjectMethodologyRule AS r
      JOIN calc.CalcSubject AS s ON s.Id = r.CalcSubjectId AND s.IsActive = 1 AND s.DeletedAt IS NULL),
subjectRegistries AS (      -- registries the subject uses only implicitly (the row filter is about document rows)
    SELECT DISTINCT sm.CalcSubjectId, i.RegistryDefId
      FROM subjectMethodologies AS sm
      JOIN calc.MethodologyVersion AS v ON v.MethodologyId = sm.MethodologyId
      JOIN implicit AS i ON i.MethodologyVersionId = v.Id AND i.BySubstance = 1
     WHERE NOT EXISTS (SELECT 1 FROM subjectMethodologies AS nm
                         JOIN calc.MethodologyVersion AS nv ON nv.MethodologyId = nm.MethodologyId AND nv.Status IN (1, 2)
                         JOIN named AS n ON n.MethodologyVersionId = nv.Id
                        WHERE nm.CalcSubjectId = sm.CalcSubjectId AND n.RegistryDefId = i.RegistryDefId)),
subjectMonths AS (          -- entry in effect in the month and changed after the month was calculated
    SELECT N'calculation subject' AS Kind, CASE WHEN sp.Status = 1 THEN N'approved' ELSE N'open' END AS MonthState,
           0 AS Already, 1 AS BySubstance, 0 AS ByRowFilter, sp.PeriodKey
      FROM calc.CalcSubjectPeriod AS sp
     WHERE sp.LastRunId IS NOT NULL
       AND EXISTS (SELECT 1
                     FROM subjectRegistries AS sr
                     JOIN dic.RegistryEntry AS e ON e.RegistryDefId = sr.RegistryDefId
                    WHERE sr.CalcSubjectId = sp.CalcSubjectId
                      AND (e.ValidFrom IS NULL OR e.ValidFrom < DATEADD(MONTH, 1, DATEFROMPARTS(sp.PeriodKey / 100, sp.PeriodKey % 100, 1)))
                      AND (e.ValidTo IS NULL OR e.ValidTo > DATEFROMPARTS(sp.PeriodKey / 100, sp.PeriodKey % 100, 1))
                      AND (sp.CalculatedAt IS NULL OR e.PeriodStart > sp.CalculatedAt
                           OR EXISTS (SELECT 1 FROM dic.RegistryValue AS rv
                                       WHERE rv.RegistryEntryId = e.Id AND rv.PeriodStart > sp.CalculatedAt))))
SELECT a.Kind, a.MonthState,
       COUNT(*) AS OutOfDateByImplicitUse,
       SUM(a.Already) AS OfThemOutOfDateToday,
       SUM(1 - a.Already) AS NewlyOutOfDate,
       SUM(CASE WHEN a.Already = 0 AND a.BySubstance = 1 THEN 1 ELSE 0 END) AS NewBySubstances,
       SUM(CASE WHEN a.Already = 0 AND a.BySubstance = 0 AND a.ByRowFilter = 1 THEN 1 ELSE 0 END) AS NewByRowFilterOnly,
       COUNT(DISTINCT a.PeriodKey) AS CalendarMonths
  FROM (SELECT * FROM documentMonths UNION ALL SELECT * FROM subjectMonths) AS a
 GROUP BY a.Kind, a.MonthState
 ORDER BY a.Kind, a.MonthState
OPTION (RECOMPILE);
