-- tools/diagnostics/override-marks-lost-values.sql
-- READ ONLY. Manual values typed over a formula from another month of a document with the year layout, whose mark was left
-- at the opened month. Run before the update (what the start will move, what is lost) and after it (what is left).
--   1st result: how many, for open years ("doc") and archived ones ("arc").
--               "ToMove": the value is still manual; the mark is moved at the start of the application or of a worker, for an
--               archived year when it is returned. "Overwritten": the recalculation has replaced the value; nothing changes it
--               back by itself. A value the person restored to the formula on purpose is in neither.
--   2nd result: the overwritten ones, for a person. LostValue is the last manual value of the cell in the change journal.
-- What to do with a line of the 2nd result: open the document in the month OwnerPeriod, look at the cell. If the lost value
-- should stand, type it again with its reason (in an approved month: open the month first). If the computed value is right,
-- there is nothing to do.
SET NOCOUNT ON;
SELECT m.*, CAST(NULL AS nvarchar(1000)) AS LostValue, CAST(NULL AS datetime2(3)) AS TypedAt, CAST(0 AS bit) AS Restored
  INTO #misplaced
  FROM (
            SELECT N'doc' AS Place, x.* FROM (
            SELECT o.PeriodKey AS OpenedPeriod, o.TableRowId AS OpenedRowId, o.ColumnDefId, o.Reason, o.SetByUserId, o.SetAt,
                   ow.PeriodKey AS OwnerPeriod, oi.Id AS OwnerInstanceId, orw.Id AS OwnerRowId,
                   i.DocumentId, i.TableDefId, r.RowKey, v.ValueNumeric, v.ValueString,
                   CAST(CASE WHEN v.IsCalculated = 0 AND v.IsEmpty = 0 THEN 1 ELSE 0 END AS bit) AS StillManual
              FROM doc.CellFormulaOverride AS o
              JOIN cfg.ColumnDef AS c ON c.Id = o.ColumnDefId AND c.DataType IN (6, 8) AND c.IsDeleted = 0
              JOIN cfg.TableDef AS t ON t.Id = c.TableDefId AND t.LayoutKind IN (0, 3) AND t.IsDeleted = 0
              JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
              JOIN cfg.TemplateVersion AS tv ON tv.Id = s.TemplateVersionId AND tv.Layout = 1
              JOIN doc.TableInstance AS i ON i.PeriodKey = o.PeriodKey AND i.Id = o.TableInstanceId AND i.SheetCopyId IS NULL
              JOIN doc.TableRow AS r ON r.PeriodKey = o.PeriodKey AND r.Id = o.TableRowId
              JOIN doc.Document AS d ON d.Id = i.DocumentId
              JOIN doc.Project AS p ON p.Id = d.ProjectId AND p.PeriodKind = 0
             CROSS APPLY (SELECT MIN(k.PeriodKey) AS PeriodKey
                            FROM doc.Period AS k
                           WHERE k.ProjectId = p.Id AND k.PeriodKey / 100 = o.PeriodKey / 100
                             AND (c.IsMonthColumn = 0 OR k.PeriodKey % 100 = c.MonthNumber)) AS ow
              LEFT JOIN doc.TableInstance AS oi ON oi.PeriodKey = ow.PeriodKey AND oi.DocumentId = i.DocumentId
                                               AND oi.TableDefId = i.TableDefId AND oi.SheetCopyId IS NULL
              LEFT JOIN doc.TableRow AS orw ON orw.PeriodKey = ow.PeriodKey AND orw.TableInstanceId = oi.Id
                                           AND orw.RowKey = r.RowKey AND orw.IsDeleted = 0
              LEFT JOIN doc.CellValue AS v ON v.PeriodKey = ow.PeriodKey AND v.TableRowId = orw.Id AND v.ColumnDefId = o.ColumnDefId
             WHERE o.SourceKind = 0 AND ow.PeriodKey IS NOT NULL AND ow.PeriodKey <> o.PeriodKey
               AND EXISTS (SELECT 1 FROM doc.Period AS k WHERE k.ProjectId = p.Id AND k.PeriodKey = o.PeriodKey)
            ) AS x
            UNION ALL
            SELECT N'arc' AS Place, x.* FROM (
            SELECT o.PeriodKey AS OpenedPeriod, o.TableRowId AS OpenedRowId, o.ColumnDefId, o.Reason, o.SetByUserId, o.SetAt,
                   ow.PeriodKey AS OwnerPeriod, oi.Id AS OwnerInstanceId, orw.Id AS OwnerRowId,
                   i.DocumentId, i.TableDefId, r.RowKey, v.ValueNumeric, v.ValueString,
                   CAST(CASE WHEN v.IsCalculated = 0 AND v.IsEmpty = 0 THEN 1 ELSE 0 END AS bit) AS StillManual
              FROM arc.CellFormulaOverride AS o
              JOIN cfg.ColumnDef AS c ON c.Id = o.ColumnDefId AND c.DataType IN (6, 8) AND c.IsDeleted = 0
              JOIN cfg.TableDef AS t ON t.Id = c.TableDefId AND t.LayoutKind IN (0, 3) AND t.IsDeleted = 0
              JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
              JOIN cfg.TemplateVersion AS tv ON tv.Id = s.TemplateVersionId AND tv.Layout = 1
              JOIN arc.TableInstance AS i ON i.PeriodKey = o.PeriodKey AND i.Id = o.TableInstanceId AND i.SheetCopyId IS NULL
              JOIN arc.TableRow AS r ON r.PeriodKey = o.PeriodKey AND r.Id = o.TableRowId
              JOIN doc.Document AS d ON d.Id = i.DocumentId
              JOIN doc.Project AS p ON p.Id = d.ProjectId AND p.PeriodKind = 0
             CROSS APPLY (SELECT MIN(k.PeriodKey) AS PeriodKey
                            FROM doc.Period AS k
                           WHERE k.ProjectId = p.Id AND k.PeriodKey / 100 = o.PeriodKey / 100
                             AND (c.IsMonthColumn = 0 OR k.PeriodKey % 100 = c.MonthNumber)) AS ow
              LEFT JOIN arc.TableInstance AS oi ON oi.PeriodKey = ow.PeriodKey AND oi.DocumentId = i.DocumentId
                                               AND oi.TableDefId = i.TableDefId AND oi.SheetCopyId IS NULL
              LEFT JOIN arc.TableRow AS orw ON orw.PeriodKey = ow.PeriodKey AND orw.TableInstanceId = oi.Id
                                           AND orw.RowKey = r.RowKey AND orw.IsDeleted = 0
              LEFT JOIN arc.CellValue AS v ON v.PeriodKey = ow.PeriodKey AND v.TableRowId = orw.Id AND v.ColumnDefId = o.ColumnDefId
             WHERE o.SourceKind = 0 AND ow.PeriodKey IS NOT NULL AND ow.PeriodKey <> o.PeriodKey
               AND EXISTS (SELECT 1 FROM doc.Period AS k WHERE k.ProjectId = p.Id AND k.PeriodKey = o.PeriodKey)
            ) AS x
) AS m;

-- The journal of the cell: the last manual value, and whether the person restored the formula after it.
UPDATE m
   SET LostValue = j.NewValue, TypedAt = j.ChangedAt,
       Restored = CASE WHEN EXISTS (
           SELECT 1 FROM (SELECT DocumentId, PeriodKey, TableRowId, ColumnDefId, Origin, ChangedAt FROM aud.CellChange
                          UNION ALL
                          SELECT DocumentId, PeriodKey, TableRowId, ColumnDefId, Origin, ChangedAt FROM arc.CellChange) AS r
            WHERE r.DocumentId = m.DocumentId AND r.PeriodKey = m.OwnerPeriod AND r.TableRowId = m.OwnerRowId
              AND r.ColumnDefId = m.ColumnDefId AND r.Origin = N'FormulaRestored' AND r.ChangedAt >= COALESCE(j.ChangedAt, m.SetAt))
           THEN 1 ELSE 0 END
  FROM #misplaced AS m
 OUTER APPLY (SELECT TOP (1) a.NewValue, a.ChangedAt
                FROM (SELECT DocumentId, PeriodKey, TableRowId, ColumnDefId, Origin, NewValue, ChangedAt FROM aud.CellChange
                      UNION ALL
                      SELECT DocumentId, PeriodKey, TableRowId, ColumnDefId, Origin, NewValue, ChangedAt FROM arc.CellChange) AS a
               WHERE a.DocumentId = m.DocumentId AND a.PeriodKey = m.OwnerPeriod AND a.TableRowId = m.OwnerRowId
                 AND a.ColumnDefId = m.ColumnDefId AND a.Origin = N'FormulaOverride'
               ORDER BY a.ChangedAt DESC) AS j
 WHERE m.StillManual = 0;

SELECT p.Place, COALESCE(SUM(CASE WHEN m.StillManual = 1 THEN 1 ELSE 0 END), 0) AS ToMove,
       COALESCE(SUM(CASE WHEN m.StillManual = 0 AND m.Restored = 0 THEN 1 ELSE 0 END), 0) AS Overwritten
  FROM (VALUES (N'doc'), (N'arc')) AS p (Place)
  LEFT JOIN #misplaced AS m ON m.Place = p.Place COLLATE DATABASE_DEFAULT
 GROUP BY p.Place
 ORDER BY p.Place DESC;

SELECT m.Place, m.DocumentId, t.Code AS TableCode, m.RowKey, c.Code AS ColumnCode, m.OwnerPeriod, m.OpenedPeriod,
       m.LostValue, COALESCE(CONVERT(nvarchar(50), m.ValueNumeric), m.ValueString) AS ValueNow,
       m.Reason, COALESCE(u.DisplayName, CONVERT(nvarchar(20), m.SetByUserId)) AS TypedBy, COALESCE(m.TypedAt, m.SetAt) AS TypedAtUtc
  FROM #misplaced AS m
  JOIN cfg.TableDef AS t ON t.Id = m.TableDefId
  JOIN cfg.ColumnDef AS c ON c.Id = m.ColumnDefId
  LEFT JOIN sec.[User] AS u ON u.Id = m.SetByUserId
 WHERE m.StillManual = 0 AND m.Restored = 0
 ORDER BY m.Place DESC, m.DocumentId, t.Code, m.RowKey, c.Code, m.OpenedPeriod;

DROP TABLE #misplaced;
