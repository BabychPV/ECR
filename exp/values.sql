SET NOCOUNT ON;
SELECT r.Id, r.DocumentId INTO #cur FROM calc.CalculationRun r JOIN doc.Document d ON d.Id = r.DocumentId
WHERE d.ProjectId = 1 AND r.Status = 'Current';
SELECT d.Id, ISNULL(c.n, 0) AS runs INTO #doc FROM doc.Document d
LEFT JOIN (SELECT DocumentId, COUNT(*) n FROM #cur GROUP BY DocumentId) c ON c.DocumentId = d.Id WHERE d.ProjectId = 1;
SELECT c.DocumentId, COUNT(*) n, CHECKSUM_AGG(BINARY_CHECKSUM(x.PeriodKey, x.MethodologyVersionId, x.TableInstanceId, x.SourceRowKey,
       x.OutputCode, x.SubstanceEntryId, x.Value, x.UnitId, x.Kind)) k
INTO #res FROM calc.CalculationResult x JOIN #cur c ON c.Id = x.CalculationRunId GROUP BY c.DocumentId;
SELECT c.DocumentId, COUNT(*) n, CHECKSUM_AGG(BINARY_CHECKSUM(i.PeriodKey, i.TableDefId, i.RowKey, i.Kind, i.ErrorCode, i.StepCode,
       i.AffectedCount)) k
INTO #iss FROM calc.CalculationIssue i JOIN #cur c ON c.Id = i.CalculationRunId GROUP BY c.DocumentId;
CREATE TABLE #cel (DocumentId bigint, n int, k int);
DECLARE @id bigint = (SELECT MIN(Id) FROM #doc);
WHILE @id IS NOT NULL
BEGIN
    INSERT INTO #cel SELECT @id, COUNT(*), CHECKSUM_AGG(BINARY_CHECKSUM(*)) FROM rpt.v_DocumentCells v WHERE v.DocumentId = @id OPTION (RECOMPILE);
    SET @id = (SELECT MIN(Id) FROM #doc WHERE Id > @id);
END;
SELECT CONCAT(d.Id, '|', d.runs, '|', ISNULL(r.n, 0), '|', r.k, '|', ISNULL(i.n, 0), '|', i.k, '|', ISNULL(c.n, 0), '|', c.k)
FROM #doc d LEFT JOIN #res r ON r.DocumentId = d.Id LEFT JOIN #iss i ON i.DocumentId = d.Id LEFT JOIN #cel c ON c.DocumentId = d.Id
ORDER BY d.Id;
