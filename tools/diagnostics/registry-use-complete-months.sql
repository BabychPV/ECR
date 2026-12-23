-- fx-registry-use-complete: document months that become out of date after the start-up step has recorded the registries that the published
-- versions read. Read-only. Counts only, no names. Run it BEFORE the upgrade: later the records exist and the answer is about the rest.
-- The exact answer needs the parser of the formulas, so there are two bounds:
--   AtLeast - a registry named in the stored dependencies of a template formula, or recorded for an imported library;
--   AtMost  - also every registry reachable from there, from the lookup columns and header fields, and from any code found in a text.
-- Nothing is queued and calculation subjects do not change: they are not counted here. It works in temporary tables of its own session.
SET NOCOUNT ON;

-- registry -> registry its field points to; a part points to its owner in the same way
SELECT DISTINCT f.RegistryDefId AS FromId, f.RefRegistryDefId AS ToId
      INTO #refs
      FROM cfg.RegistryFieldDef AS f
     WHERE f.DataType = 5 AND f.RefRegistryDefId IS NOT NULL AND f.RefRegistryDefId <> f.RegistryDefId;

WITH paths AS (
    SELECT rd.Id AS FromId, rd.Id AS ToId, CAST(CONCAT(N',', rd.Id, N',') AS nvarchar(400)) AS Trail, 0 AS Depth
      FROM cfg.RegistryDef AS rd
    UNION ALL
    SELECT p.FromId, r.ToId, CAST(CONCAT(p.Trail, r.ToId, N',') AS nvarchar(400)), p.Depth + 1
      FROM paths AS p
      JOIN #refs AS r ON r.FromId = p.ToId
     WHERE p.Depth < 8 AND CHARINDEX(CONCAT(N',', r.ToId, N','), p.Trail) = 0)
SELECT DISTINCT FromId, ToId INTO #reach
      FROM paths;
CREATE CLUSTERED INDEX c ON #reach (FromId, ToId);

-- live formulas of published template versions
SELECT f.Id, f.TableDefId, f.Expression, s.TemplateVersionId,
           CASE WHEN EXISTS (SELECT 1 FROM cfg.FormulaDependency AS d WHERE d.SourceKind = 0 AND d.FormulaDefId = f.Id)
                THEN 1 ELSE 0 END AS HasDependencies
      INTO #formulas
      FROM cfg.FormulaDef AS f
      JOIN cfg.TableDef AS t ON t.Id = f.TableDefId
      JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
      JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId AND v.Status IN (1, 2)
     WHERE f.IsDeleted = 0;
CREATE CLUSTERED INDEX c ON #formulas (Id);
SELECT DISTINCT f.Expression INTO #texts FROM #formulas AS f WHERE f.Expression LIKE N'%REG%';   -- every registry function begins so

-- header fields (IsHeader = 1) and lookup columns of a template version
SELECT h.TemplateVersionId, h.LookupRegistryDefId AS RegistryDefId, 1 AS IsHeader
      INTO #versionLookups
      FROM cfg.HeaderFieldDef AS h
     WHERE h.IsDeleted = 0 AND h.LookupRegistryDefId IS NOT NULL
    UNION
    SELECT s.TemplateVersionId, c.LookupRegistryDefId, 0
      FROM cfg.ColumnDef AS c
      JOIN cfg.TableDef AS t ON t.Id = c.TableDefId
      JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
     WHERE c.IsDeleted = 0 AND c.LookupRegistryDefId IS NOT NULL;

SELECT f.TableDefId, rd.Id AS RegistryDefId, 1 AS Certain
      INTO #templateDirect
      FROM #formulas AS f
      JOIN cfg.FormulaDependency AS d ON d.SourceKind = 0 AND d.FormulaDefId = f.Id AND d.DependsOnKind = 2 AND d.TableDefId IS NULL
      JOIN cfg.RegistryDef AS rd ON rd.Code = d.RowKey AND rd.IsActive = 1
    UNION
    SELECT f.TableDefId, c.LookupRegistryDefId, 0
      FROM #formulas AS f
      JOIN cfg.FormulaDependency AS d ON d.SourceKind = 0 AND d.FormulaDefId = f.Id
      JOIN cfg.ColumnDef AS c ON c.Id = d.ColumnDefId AND c.LookupRegistryDefId IS NOT NULL
    UNION
    SELECT f.TableDefId, l.RegistryDefId, 0
      FROM #formulas AS f
      JOIN cfg.FormulaDependency AS d ON d.SourceKind = 0 AND d.FormulaDefId = f.Id AND d.DependsOnKind = 1
      JOIN #versionLookups AS l ON l.TemplateVersionId = f.TemplateVersionId AND l.IsHeader = 1
    UNION                   -- published before the dependencies were stored
    SELECT f.TableDefId, l.RegistryDefId, 0
      FROM #formulas AS f
      JOIN #versionLookups AS l ON l.TemplateVersionId = f.TemplateVersionId
     WHERE f.HasDependencies = 0
    UNION
    SELECT f.TableDefId, rd.Id, 0
      FROM #texts AS x                       -- the distinct texts: thousands of formulas share a few hundred of them
      JOIN cfg.RegistryDef AS rd ON CHARINDEX(rd.Code, x.Expression) > 0
      JOIN #formulas AS f ON f.Expression = x.Expression;

SELECT d.TableDefId, r.ToId AS RegistryDefId, MAX(CASE WHEN r.ToId = d.RegistryDefId THEN d.Certain ELSE 0 END) AS Certain
      INTO #templateReads
      FROM #templateDirect AS d
      JOIN #reach AS r ON r.FromId = d.RegistryDefId
     GROUP BY d.TableDefId, r.ToId;
CREATE CLUSTERED INDEX c ON #templateReads (TableDefId, RegistryDefId);

-- what a methodology version has today
SELECT DISTINCT u.SourceId AS VersionId, u.RegistryDefId,
           CASE WHEN u.FormulaCode IN (N'(substances)', N'(row filter)') THEN 0 ELSE 1 END AS IsRead
      INTO #recorded
      FROM cfg.RegistryUse AS u
     WHERE u.SourceKind = 1;

-- the texts in capitals and compared by code: the search is ten times faster
SELECT v.Id, v.MethodologyId, UPPER(v.ScriptText) COLLATE Latin1_General_BIN2 AS ScriptText INTO #published
      FROM calc.MethodologyVersion AS v WHERE v.Status IN (1, 2);

WITH libraries AS (              -- a version and every published version of the libraries it imports, also through another library
    SELECT v.Id AS VersionId, lv.Id AS LibraryVersionId, 1 AS Depth
      FROM #published AS v
      JOIN calc.MethodologyImport AS i ON i.MethodologyVersionId = v.Id
      JOIN #published AS lv ON lv.MethodologyId = i.ImportedMethodologyId
    UNION ALL
    SELECT l.VersionId, lv.Id, l.Depth + 1
      FROM libraries AS l
      JOIN calc.MethodologyImport AS i ON i.MethodologyVersionId = l.LibraryVersionId
      JOIN #published AS lv ON lv.MethodologyId = i.ImportedMethodologyId
     WHERE l.Depth < 4)
-- a version with itself and its libraries
SELECT v.Id AS VersionId, v.Id AS SourceVersionId INTO #sources
      FROM #published AS v
    UNION
    SELECT l.VersionId, l.LibraryVersionId FROM libraries AS l;

-- registry codes found in the texts of a version
SELECT v.Id AS VersionId, rd.Id AS RegistryDefId
      INTO #codes
      FROM #published AS v
      JOIN cfg.RegistryDef AS rd ON CHARINDEX(UPPER(rd.Code) COLLATE Latin1_General_BIN2, v.ScriptText) > 0
    UNION
    SELECT f.MethodologyVersionId, rd.Id
      FROM calc.MethodologyFormula AS f
      JOIN cfg.RegistryDef AS rd ON CHARINDEX(UPPER(rd.Code) COLLATE Latin1_General_BIN2, UPPER(f.Expression) COLLATE Latin1_General_BIN2) > 0
    UNION
    SELECT c.MethodologyVersionId, rd.Id
      FROM calc.CategoryRule AS c
      JOIN cfg.RegistryDef AS rd ON CHARINDEX(UPPER(rd.Code) COLLATE Latin1_General_BIN2, UPPER(c.Expression) COLLATE Latin1_General_BIN2) > 0;

SELECT s.VersionId, r.RegistryDefId, CASE WHEN s.SourceVersionId <> s.VersionId THEN 1 ELSE 0 END AS Certain
      INTO #methodologyDirect
      FROM #sources AS s
      JOIN #recorded AS r ON r.VersionId = s.SourceVersionId AND r.IsRead = 1
    UNION
    SELECT s.VersionId, c.RegistryDefId, 0
      FROM #sources AS s
      JOIN #codes AS c ON c.VersionId = s.SourceVersionId
    UNION
    SELECT s.VersionId, c.LookupRegistryDefId, 0
      FROM #sources AS s
      JOIN #published AS v ON v.Id = s.SourceVersionId
      JOIN cfg.CalculationBinding AS b ON b.MethodologyId = v.MethodologyId
      JOIN cfg.ColumnDef AS c ON c.TableDefId = b.TableDefId AND c.IsDeleted = 0 AND c.LookupRegistryDefId IS NOT NULL;

-- only what has no record yet
SELECT d.VersionId, r.ToId AS RegistryDefId, MAX(CASE WHEN r.ToId = d.RegistryDefId THEN d.Certain ELSE 0 END) AS Certain
      INTO #methodologyReads
      FROM #methodologyDirect AS d
      JOIN #reach AS r ON r.FromId = d.RegistryDefId
     WHERE NOT EXISTS (SELECT 1 FROM #recorded AS k WHERE k.VersionId = d.VersionId AND k.RegistryDefId = r.ToId)
     GROUP BY d.VersionId, r.ToId;

-- as in StaleResultsQuery: the current run that gave the results of a document month
SELECT cr.DocumentId, cr.PeriodKey, MAX(r.Id) AS RunId
      INTO #resultRuns
      FROM calc.CalculationResult AS cr
      JOIN calc.CalculationRun AS r ON r.Id = cr.CalculationRunId AND r.PeriodKey = cr.PeriodKey
     WHERE r.Status = N'Current' AND cr.DocumentId IS NOT NULL
     GROUP BY cr.DocumentId, cr.PeriodKey;
CREATE CLUSTERED INDEX c ON #resultRuns (RunId, DocumentId, PeriodKey);

SELECT DISTINCT x.DocumentId, x.PeriodKey, x.RunId, cr.MethodologyVersionId
      INTO #results
      FROM #resultRuns AS x
      JOIN calc.CalculationResult AS cr
        ON cr.CalculationRunId = x.RunId AND cr.DocumentId = x.DocumentId AND cr.PeriodKey = x.PeriodKey;
CREATE CLUSTERED INDEX c ON #results (DocumentId, PeriodKey);

-- as in StaleFormulaRegistries: the newest current run of the document or of its project
SELECT a.DocumentId, a.PeriodKey, MAX(a.RunId) AS RunId
      INTO #newestRuns
      FROM (SELECT r.DocumentId, r.PeriodKey, r.Id AS RunId
              FROM calc.CalculationRun AS r
             WHERE r.Status = N'Current' AND r.DocumentId IS NOT NULL
            UNION ALL
            SELECT d.Id, r.PeriodKey, r.Id
              FROM calc.CalculationRun AS r
              JOIN doc.Document AS d ON d.ProjectId = r.ProjectId
             WHERE r.Status = N'Current' AND r.DocumentId IS NULL) AS a
     GROUP BY a.DocumentId, a.PeriodKey;
CREATE CLUSTERED INDEX c ON #newestRuns (DocumentId, PeriodKey);

-- a registry changed after the run and will be known as read by the month
SELECT v.DocumentId, v.PeriodKey, r.StartedAt, m.Certain
      INTO #changed
      FROM #results AS v
      JOIN calc.CalculationRun AS r ON r.Id = v.RunId
      JOIN #methodologyReads AS m ON m.VersionId = v.MethodologyVersionId
      JOIN cfg.RegistryDef AS rd ON rd.Id = m.RegistryDefId AND rd.DataChangedAt > COALESCE(r.InputsAsOfUtc, r.StartedAt)
    UNION ALL
    SELECT n.DocumentId, n.PeriodKey, r.StartedAt, t.Certain
      FROM #newestRuns AS n
      JOIN calc.CalculationRun AS r ON r.Id = n.RunId
      JOIN doc.TableInstance AS ti ON ti.DocumentId = n.DocumentId AND ti.PeriodKey = n.PeriodKey
      JOIN #templateReads AS t ON t.TableDefId = ti.TableDefId
      JOIN cfg.RegistryDef AS rd ON rd.Id = t.RegistryDefId AND rd.DataChangedAt > COALESCE(r.InputsAsOfUtc, r.StartedAt);

SELECT c.DocumentId, c.PeriodKey, MIN(c.StartedAt) AS StartedAt, MAX(c.Certain) AS Certain
      INTO #stale
      FROM #changed AS c
     GROUP BY c.DocumentId, c.PeriodKey;

SELECT CASE WHEN pr.Status = 4 OR pr.IsArchiving = 1 THEN N'archived project'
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
           CASE WHEN EXISTS (SELECT 1 FROM #results AS v
                               JOIN calc.CalculationRun AS r ON r.Id = v.RunId
                               JOIN #recorded AS k ON k.VersionId = v.MethodologyVersionId
                               JOIN cfg.RegistryDef AS rd ON rd.Id = k.RegistryDefId AND rd.DataChangedAt > COALESCE(r.InputsAsOfUtc, r.StartedAt)
                              WHERE v.DocumentId = s.DocumentId AND v.PeriodKey = s.PeriodKey)
                  OR EXISTS (SELECT 1 FROM aud.CellChange AS c
                              WHERE c.DocumentId = s.DocumentId AND c.PeriodKey = s.PeriodKey AND c.ChangedAt > s.StartedAt
                                AND c.Origin NOT IN (N'Recalculation', N'CalcError', N'CalcErrorResolved'))
                  OR EXISTS (SELECT 1 FROM aud.RowChange AS c
                              WHERE c.DocumentId = s.DocumentId AND c.PeriodKey = s.PeriodKey AND c.ChangedAt > s.StartedAt
                                AND c.Origin NOT IN (N'Recalculation', N'CalcError', N'CalcErrorResolved'))
                THEN 1 ELSE 0 END AS Already,
           s.Certain, s.PeriodKey
      INTO #months
      FROM #stale AS s
      JOIN doc.Document AS d ON d.Id = s.DocumentId
      JOIN doc.Project AS pr ON pr.Id = d.ProjectId
      LEFT JOIN doc.Period AS p ON p.ProjectId = d.ProjectId AND p.PeriodKey = s.PeriodKey;
SELECT m.MonthState,
       SUM(m.Certain) AS AtLeast,
       COUNT(*) AS AtMost,
       SUM(m.Already) AS OfThemOutOfDateToday,
       SUM(CASE WHEN m.Already = 0 THEN m.Certain ELSE 0 END) AS NewAtLeast,
       SUM(1 - m.Already) AS NewAtMost,
       COUNT(DISTINCT m.PeriodKey) AS CalendarMonths
  FROM #months AS m
 GROUP BY m.MonthState
 ORDER BY m.MonthState
OPTION (RECOMPILE);
