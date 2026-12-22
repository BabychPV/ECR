-- Read only. Run on a copy. @p is the month with the most current runs.
SET NOCOUNT ON; SET STATISTICS IO, TIME ON;
DECLARE @p int = (SELECT TOP (1) PeriodKey FROM calc.CalculationRun WHERE Status = N'Current' GROUP BY PeriodKey ORDER BY COUNT(*) DESC, PeriodKey DESC);
DECLARE @t int = (SELECT TOP (1) TableDefId FROM doc.TableInstance GROUP BY TableDefId ORDER BY COUNT(*) DESC);
SELECT @p AS PeriodKey, (SELECT COUNT(*) FROM doc.Document) AS Documents, (SELECT COUNT(*) FROM doc.TableInstance) AS TableInstances,
       (SELECT COUNT(*) FROM wf.ApprovalState) AS Approvals, (SELECT COUNT(*) FROM aud.StructureChange) AS StructureChanges;

-- 0. How many changes the branch starts from. Expected: 0 right after the upgrade; seek IX_StructureChange_Recalc (EntityType, Operation).
SELECT COUNT_BIG(*) FROM aud.StructureChange AS sc
 WHERE sc.EntityType = N'cfg.CalculationBinding' AND sc.Operation IN (N'CreatePublished', N'UpdatePublished');

-- 1. The new branch alone, whole month (list, map). Expected: seek on StructureChange first; with 0 changes no reads of doc.TableInstance.
SELECT x.DocumentId, ch.ChangedAt
  FROM (SELECT b.TableDefId, b.MethodologyId, sc.ChangedAt, td.SheetDefId, tv.WorkflowMode
          FROM aud.StructureChange AS sc
          JOIN cfg.CalculationBinding AS b ON b.Id = sc.EntityId
          JOIN cfg.TableDef AS td ON td.Id = b.TableDefId
          JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
          JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId
         WHERE sc.EntityType = N'cfg.CalculationBinding' AND sc.Operation IN (N'CreatePublished', N'UpdatePublished')
           AND NOT EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS snap WHERE snap.PeriodKey = @p)) AS ch
  JOIN doc.TableInstance AS ti
    ON ti.TableDefId = ch.TableDefId
   AND ti.PeriodKey IN (@p/100*100+1, @p/100*100+2, @p/100*100+3, @p/100*100+4, @p/100*100+5, @p/100*100+6,
                        @p/100*100+7, @p/100*100+8, @p/100*100+9, @p/100*100+10, @p/100*100+11, @p/100*100+12)
  JOIN (SELECT fr.DocumentId, MAX(fr.RunId) AS RunId
          FROM (SELECT dd.Id AS DocumentId, r1.Id AS RunId FROM doc.Document AS dd
                  JOIN calc.CalculationRun AS r1 ON r1.DocumentId = dd.Id AND r1.ProjectId = dd.ProjectId
                   AND r1.PeriodKey = @p AND r1.Status = N'Current'
                UNION ALL
                SELECT dd.Id, r1.Id FROM doc.Document AS dd
                  JOIN calc.CalculationRun AS r1 ON r1.DocumentId IS NULL AND r1.ProjectId = dd.ProjectId
                   AND r1.PeriodKey = @p AND r1.Status = N'Current') AS fr
         GROUP BY fr.DocumentId) AS x ON x.DocumentId = ti.DocumentId
  LEFT JOIN wf.ApprovalState AS st
    ON st.DocumentId = x.DocumentId AND st.SheetDefId = ch.SheetDefId AND st.PeriodKey = @p AND st.SheetCopyId IS NULL
   AND ch.WorkflowMode = 0
  JOIN calc.CalculationRun AS r
    ON r.Id = x.RunId
   AND CASE WHEN st.Status = 2 AND COALESCE(st.ApprovedAt, ch.ChangedAt) <= ch.ChangedAt THEN 0 ELSE 1 END = 1
   AND ch.ChangedAt > CASE WHEN st.ApprovedAt < r.StartedAt AND (st.Status = 2 OR st.ReopenedAt > r.StartedAt) THEN st.ApprovedAt
        WHEN CASE WHEN ISJSON(r.ModulesProfileJson) = 1 THEN JSON_VALUE(r.ModulesProfileJson, '$.inputsScope') END
             IN (N'doc', CONCAT(N'sheet:', ch.SheetDefId)) THEN r.StartedAt
        ELSE COALESCE(r.InputsAsOfUtc, r.StartedAt) END
  JOIN doc.Period AS pe ON pe.ProjectId = r.ProjectId AND pe.PeriodKey = @p
  JOIN calc.MethodologyVersion AS v ON v.MethodologyId = ch.MethodologyId AND v.Status IN (1, 2) AND v.EffectiveFrom <= pe.PeriodEnd;

-- 1b. The same WITH changes: the records made before the update stand in for new ones.
SELECT x.DocumentId, ch.ChangedAt
  FROM (SELECT b.TableDefId, b.MethodologyId, sc.ChangedAt, td.SheetDefId, tv.WorkflowMode
          FROM aud.StructureChange AS sc
          JOIN cfg.CalculationBinding AS b ON b.Id = sc.EntityId
          JOIN cfg.TableDef AS td ON td.Id = b.TableDefId
          JOIN cfg.SheetDef AS sd ON sd.Id = td.SheetDefId
          JOIN cfg.TemplateVersion AS tv ON tv.Id = sd.TemplateVersionId
         WHERE sc.EntityType = N'cfg.CalculationBinding' AND sc.Operation IN (N'Create', N'Update')
           AND NOT EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod AS snap WHERE snap.PeriodKey = @p)) AS ch
  JOIN doc.TableInstance AS ti
    ON ti.TableDefId = ch.TableDefId
   AND ti.PeriodKey IN (@p/100*100+1, @p/100*100+2, @p/100*100+3, @p/100*100+4, @p/100*100+5, @p/100*100+6,
                        @p/100*100+7, @p/100*100+8, @p/100*100+9, @p/100*100+10, @p/100*100+11, @p/100*100+12)
  JOIN (SELECT fr.DocumentId, MAX(fr.RunId) AS RunId
          FROM (SELECT dd.Id AS DocumentId, r1.Id AS RunId FROM doc.Document AS dd
                  JOIN calc.CalculationRun AS r1 ON r1.DocumentId = dd.Id AND r1.ProjectId = dd.ProjectId
                   AND r1.PeriodKey = @p AND r1.Status = N'Current'
                UNION ALL
                SELECT dd.Id, r1.Id FROM doc.Document AS dd
                  JOIN calc.CalculationRun AS r1 ON r1.DocumentId IS NULL AND r1.ProjectId = dd.ProjectId
                   AND r1.PeriodKey = @p AND r1.Status = N'Current') AS fr
         GROUP BY fr.DocumentId) AS x ON x.DocumentId = ti.DocumentId
  LEFT JOIN wf.ApprovalState AS st
    ON st.DocumentId = x.DocumentId AND st.SheetDefId = ch.SheetDefId AND st.PeriodKey = @p AND st.SheetCopyId IS NULL
   AND ch.WorkflowMode = 0
  JOIN calc.CalculationRun AS r
    ON r.Id = x.RunId
   AND CASE WHEN st.Status = 2 AND COALESCE(st.ApprovedAt, ch.ChangedAt) <= ch.ChangedAt THEN 0 ELSE 1 END = 1
   AND ch.ChangedAt > CASE WHEN st.ApprovedAt < r.StartedAt AND (st.Status = 2 OR st.ReopenedAt > r.StartedAt) THEN st.ApprovedAt
        WHEN CASE WHEN ISJSON(r.ModulesProfileJson) = 1 THEN JSON_VALUE(r.ModulesProfileJson, '$.inputsScope') END
             IN (N'doc', CONCAT(N'sheet:', ch.SheetDefId)) THEN r.StartedAt
        ELSE COALESCE(r.InputsAsOfUtc, r.StartedAt) END
  JOIN doc.Period AS pe ON pe.ProjectId = r.ProjectId AND pe.PeriodKey = @p
  JOIN calc.MethodologyVersion AS v ON v.MethodologyId = ch.MethodologyId AND v.Status IN (1, 2) AND v.EffectiveFrom <= pe.PeriodEnd;

-- 2. The two questions of a SAVE (a rare action of an administrator). There is no index by table or by sheet, so both read an index of the
--    table from end to end: doc.TableInstance (as the publication already does) and wf.ApprovalState. @t is the table with the most documents.
SELECT COUNT(*) FROM (SELECT DISTINCT ti.DocumentId, ti.PeriodKey / 100 AS Yr FROM doc.TableInstance AS ti WHERE ti.TableDefId = @t) AS y;
SELECT COUNT(*) FROM cfg.TableDef AS td JOIN wf.ApprovalState AS a ON a.SheetDefId = td.SheetDefId AND a.Status IN (1, 2) WHERE td.Id = @t;

-- 3. Indexes. Expected: IX_StructureChange_Recalc; UQ_ApprovalState (DocumentId, SheetDefId, PeriodKey, SheetCopyId) is what the branch seeks.
SELECT OBJECT_SCHEMA_NAME(i.object_id) + N'.' + OBJECT_NAME(i.object_id) AS T, i.name, c.key_ordinal, COL_NAME(c.object_id, c.column_id) AS Col
  FROM sys.indexes AS i JOIN sys.index_columns AS c ON c.object_id = i.object_id AND c.index_id = i.index_id AND c.key_ordinal > 0
 WHERE i.object_id IN (OBJECT_ID(N'aud.StructureChange'), OBJECT_ID(N'wf.ApprovalState'), OBJECT_ID(N'doc.TableInstance'),
                       OBJECT_ID(N'calc.CalculationRun'), OBJECT_ID(N'calc.CalculationResult'))
 ORDER BY T, i.name, c.key_ordinal;
-- Before/after for whole statements: run the list page, the card and the results panel once on dev and once on
-- this branch with Query Store on, and compare logical reads and the NUMBER of commands (it must not change).
