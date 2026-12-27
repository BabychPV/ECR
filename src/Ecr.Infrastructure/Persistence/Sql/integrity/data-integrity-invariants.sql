-- Data integrity invariants of calculated data (integ-data-integrity-invariants, human 20.12:
-- "100 % guarantee: data equals calculated values, no duplicates, every allowed manipulation keeps them correct or absent").
--
-- ONE set-based SELECT per rule, read-only. The same file is run by the product (ConsistencyCheckJob via
-- DataIntegrityInvariantChecks, embedded resource) and by tools/check-data-integrity.ps1 - one source of truth.
--
-- Contract of every section (marker line "-- @rule <CODE>"):
--   parameters  @ProjectId int NULL      - document rules: only this project; subject rules are skipped when set
--               @CalcSubjectId int NULL  - subject rules: only this subject; document rules are skipped when set
--               @GraceBefore datetime2   - UTC moment; input changes newer than it are still being recalculated
--               @Limit int               - at most @Limit + 1 rows (the extra row says "more than the limit")
--   columns     EntityId bigint, PeriodKey int NULL, DocumentId bigint NULL, RunId bigint NULL, Info nvarchar(400) NULL, Cnt int
--
-- "Effective current result" (the rows every reader shows, CurrentRunSelection.Effective): a document row of a Current run that
-- is either the document's own run, or a project run (DocumentId NULL) while the document has no own Current run of that period.
-- "res": the results a rule reads. All projects - the whole table, the server chooses how. One project with few results ("size") - a
-- seek per run: left to itself the server at times scans the results of everybody and drops the foreign ones by a bitmap. One project
-- with many - the server chooses again: a seek reads three pages for every row then. The seek is by the run alone: a result of another
-- month than its run is a fault to be found (CALC_PERIOD_MIXED_RUNS), so the month must not narrow it.
-- Only SELECT: no INSERT/UPDATE/DELETE/MERGE/EXEC/DDL (guarded by DataIntegrityInvariantsTests).

-- @rule CALC_DUPLICATE_CURRENT_RESULT
-- Rows are first collapsed per run by a hash aggregate over the result table alone (no join, no sort spill: live 20.12,
-- 640 k subject rows - 3 s instead of 36-45 s with the join first), then only groups of effective Current runs are kept
-- and regrouped by methodology (two versions of one methodology for the same row are a duplicate too).
WITH cur AS (
    SELECT r.Id, r.PeriodKey, r.DocumentId
      FROM calc.CalculationRun AS r
     WHERE r.Status = N'Current' AND r.ProjectId IS NOT NULL AND @CalcSubjectId IS NULL
       AND (@ProjectId IS NULL OR r.ProjectId = @ProjectId)),
size AS (
    SELECT COUNT(*) AS n
      FROM (SELECT TOP (5001) r.Id
              FROM cur AS r
              JOIN calc.CalculationResult AS cr WITH (FORCESEEK (IX_CalculationResult_Run (CalculationRunId))) ON cr.CalculationRunId = r.Id
             WHERE @ProjectId IS NOT NULL) AS few),
res AS (
    SELECT cr.Id, cr.CalculationRunId, cr.DocumentId, cr.PeriodKey, cr.TableInstanceId, cr.SourceRowKey,
           cr.MethodologyVersionId, cr.OutputCode, cr.SubstanceEntryId, cr.Kind
      FROM calc.CalculationResult AS cr
     WHERE @ProjectId IS NULL OR (SELECT n FROM size) > 5000
    UNION ALL
    SELECT cr.Id, cr.CalculationRunId, cr.DocumentId, cr.PeriodKey, cr.TableInstanceId, cr.SourceRowKey,
           cr.MethodologyVersionId, cr.OutputCode, cr.SubstanceEntryId, cr.Kind
      FROM cur AS r
      JOIN calc.CalculationResult AS cr WITH (FORCESEEK (IX_CalculationResult_Run (CalculationRunId))) ON cr.CalculationRunId = r.Id
     WHERE @ProjectId IS NOT NULL AND (SELECT n FROM size) <= 5000),
docRows AS (
    SELECT cr.CalculationRunId, cr.DocumentId, cr.PeriodKey, cr.TableInstanceId, cr.SourceRowKey, cr.MethodologyVersionId,
           cr.OutputCode, cr.SubstanceEntryId, cr.Kind, COUNT_BIG(*) AS n, MIN(cr.Id) AS FirstId
      FROM res AS cr
     WHERE cr.DocumentId IS NOT NULL AND @CalcSubjectId IS NULL
     GROUP BY cr.CalculationRunId, cr.DocumentId, cr.PeriodKey, cr.TableInstanceId, cr.SourceRowKey, cr.MethodologyVersionId,
              cr.OutputCode, cr.SubstanceEntryId, cr.Kind),
subjectRows AS (
    SELECT cr.CalculationRunId, cr.CalcSubjectId, cr.PeriodKey, cr.SourceRowKey, cr.MethodologyVersionId, cr.OutputCode,
           cr.SubstanceEntryId, cr.Kind, COUNT_BIG(*) AS n, MIN(cr.Id) AS FirstId
      FROM calc.CalculationResult AS cr
     WHERE cr.CalcSubjectId IS NOT NULL AND @ProjectId IS NULL AND (@CalcSubjectId IS NULL OR cr.CalcSubjectId = @CalcSubjectId)
     GROUP BY cr.CalculationRunId, cr.CalcSubjectId, cr.PeriodKey, cr.SourceRowKey, cr.MethodologyVersionId, cr.OutputCode,
              cr.SubstanceEntryId, cr.Kind),
dup AS (
    SELECT MIN(g.FirstId) AS EntityId, g.PeriodKey, g.DocumentId, MIN(g.CalculationRunId) AS RunId,
           CONCAT(MIN(g.OutputCode), N' / ', ISNULL(MIN(g.SourceRowKey), N'-')) AS Info, CAST(SUM(g.n) AS int) AS Cnt
      FROM docRows AS g
      JOIN cur AS r ON r.Id = g.CalculationRunId
      JOIN calc.MethodologyVersion AS mv ON mv.Id = g.MethodologyVersionId
     WHERE r.DocumentId = g.DocumentId
        OR (r.DocumentId IS NULL
            AND NOT EXISTS (SELECT 1 FROM cur AS own WHERE own.DocumentId = g.DocumentId AND own.PeriodKey = g.PeriodKey))
     GROUP BY g.DocumentId, g.PeriodKey, g.TableInstanceId, g.SourceRowKey, mv.MethodologyId, g.OutputCode, g.SubstanceEntryId, g.Kind
    HAVING SUM(g.n) > 1
    UNION ALL
    SELECT MIN(g.FirstId), g.PeriodKey, NULL, MIN(g.CalculationRunId),
           CONCAT(N'subject ', g.CalcSubjectId, N': ', MIN(g.OutputCode), N' / ', ISNULL(MIN(g.SourceRowKey), N'-')),
           CAST(SUM(g.n) AS int)
      FROM subjectRows AS g
      JOIN calc.CalculationRun AS r ON r.Id = g.CalculationRunId AND r.Status = N'Current'
      JOIN calc.MethodologyVersion AS mv ON mv.Id = g.MethodologyVersionId
     GROUP BY g.CalcSubjectId, g.PeriodKey, g.SourceRowKey, mv.MethodologyId, g.OutputCode, g.SubstanceEntryId, g.Kind
    HAVING SUM(g.n) > 1)
SELECT TOP (@Limit + 1) EntityId, PeriodKey, DocumentId, RunId, Info, Cnt FROM dup ORDER BY EntityId
OPTION (RECOMPILE);

-- @rule CALC_CURRENT_RUN_NOT_SUCCEEDED
SELECT TOP (@Limit + 1)
       r.Id AS EntityId, r.PeriodKey, r.DocumentId, r.Id AS RunId,
       CASE WHEN r.FinishedAt IS NULL THEN N'unfinished'
            WHEN r.ErrorMessage IS NOT NULL THEN N'error'
            ELSE N'finishedBeforeStart' END AS Info,
       1 AS Cnt
  FROM calc.CalculationRun AS r
 WHERE r.Status = N'Current'
   AND (r.FinishedAt IS NULL OR r.FinishedAt < r.StartedAt OR r.ErrorMessage IS NOT NULL)
   AND (r.ProjectId IS NULL OR @CalcSubjectId IS NULL)
   AND (r.CalcSubjectId IS NULL OR @ProjectId IS NULL)
   AND (@ProjectId IS NULL OR r.ProjectId = @ProjectId)
   AND (@CalcSubjectId IS NULL OR r.CalcSubjectId = @CalcSubjectId)
 ORDER BY r.Id
OPTION (RECOMPILE);

-- @rule CALC_UNMARKED_INPUT_CHANGE
-- "Marked" = the stale marker shows the period out of date: an input change after the run start in EITHER journal (the product
-- predicate StaleInputChanges, fx-stale-on-row-delete). Since that fix the row change itself marks the period, so a finding here
-- means the marker and this file disagree on what an input change is.
WITH cur AS (
    SELECT r.Id, r.PeriodKey, r.DocumentId, r.StartedAt
      FROM calc.CalculationRun AS r
     WHERE r.Status = N'Current' AND r.ProjectId IS NOT NULL AND @CalcSubjectId IS NULL
       AND (@ProjectId IS NULL OR r.ProjectId = @ProjectId)),
eff AS (
    SELECT cr.DocumentId, cr.PeriodKey, MAX(r.StartedAt) AS StartedAt, MAX(r.Id) AS RunId
      FROM cur AS r
      JOIN calc.CalculationResult AS cr ON cr.CalculationRunId = r.Id
     WHERE cr.DocumentId IS NOT NULL
       AND (r.DocumentId = cr.DocumentId
            OR (r.DocumentId IS NULL
                AND NOT EXISTS (SELECT 1 FROM cur AS own WHERE own.DocumentId = cr.DocumentId AND own.PeriodKey = cr.PeriodKey)))
     GROUP BY cr.DocumentId, cr.PeriodKey)
SELECT TOP (@Limit + 1)
       MIN(rc.Id) AS EntityId, e.PeriodKey, e.DocumentId, MIN(e.RunId) AS RunId, MIN(rc.RowKey) AS Info, COUNT(*) AS Cnt
  FROM eff AS e
  JOIN aud.RowChange AS rc
    ON rc.DocumentId = e.DocumentId AND rc.PeriodKey = e.PeriodKey
   AND rc.ChangedAt > e.StartedAt AND rc.ChangedAt < @GraceBefore
   AND rc.Origin NOT IN (N'Recalculation', N'CalcError', N'CalcErrorResolved')
 WHERE NOT EXISTS (SELECT 1
                     FROM aud.CellChange AS c
                    WHERE c.DocumentId = e.DocumentId AND c.PeriodKey = e.PeriodKey AND c.ChangedAt > e.StartedAt
                      AND c.Origin NOT IN (N'Recalculation', N'CalcError', N'CalcErrorResolved'))
   AND NOT EXISTS (SELECT 1
                     FROM aud.RowChange AS m
                    WHERE m.DocumentId = e.DocumentId AND m.PeriodKey = e.PeriodKey AND m.ChangedAt > e.StartedAt
                      AND m.Origin NOT IN (N'Recalculation', N'CalcError', N'CalcErrorResolved'))
 GROUP BY e.DocumentId, e.PeriodKey
 ORDER BY MIN(rc.Id)
OPTION (RECOMPILE);

-- @rule CALC_PERIOD_MIXED_RUNS
WITH cur AS (
    SELECT r.Id, r.PeriodKey, r.DocumentId, r.ProjectId, r.CalcSubjectId
      FROM calc.CalculationRun AS r
     WHERE r.Status = N'Current'
       AND (r.ProjectId IS NULL OR @CalcSubjectId IS NULL)
       AND (r.CalcSubjectId IS NULL OR @ProjectId IS NULL)
       AND (@ProjectId IS NULL OR r.ProjectId = @ProjectId)
       AND (@CalcSubjectId IS NULL OR r.CalcSubjectId = @CalcSubjectId)),
size AS (
    SELECT COUNT(*) AS n
      FROM (SELECT TOP (5001) r.Id
              FROM cur AS r
              JOIN calc.CalculationResult AS cr WITH (FORCESEEK (IX_CalculationResult_Run (CalculationRunId))) ON cr.CalculationRunId = r.Id
             WHERE @ProjectId IS NOT NULL) AS few),
res AS (
    SELECT cr.Id, cr.CalculationRunId, cr.DocumentId, cr.PeriodKey
      FROM calc.CalculationResult AS cr
     WHERE @ProjectId IS NULL OR (SELECT n FROM size) > 5000
    UNION ALL
    SELECT cr.Id, cr.CalculationRunId, cr.DocumentId, cr.PeriodKey
      FROM cur AS r
      JOIN calc.CalculationResult AS cr WITH (FORCESEEK (IX_CalculationResult_Run (CalculationRunId))) ON cr.CalculationRunId = r.Id
     WHERE @ProjectId IS NOT NULL AND (SELECT n FROM size) <= 5000),
mixed AS (
    SELECT MIN(cr.Id) AS EntityId, cr.PeriodKey, cr.DocumentId, MIN(cr.CalculationRunId) AS RunId,
           CONCAT(N'runs ', MIN(cr.CalculationRunId), N'..', MAX(cr.CalculationRunId)) AS Info,
           COUNT(DISTINCT cr.CalculationRunId) AS Cnt
      FROM cur AS r
      JOIN res AS cr ON cr.CalculationRunId = r.Id
     WHERE r.ProjectId IS NOT NULL AND cr.DocumentId IS NOT NULL
       AND (r.DocumentId = cr.DocumentId
            OR (r.DocumentId IS NULL
                AND NOT EXISTS (SELECT 1 FROM cur AS own WHERE own.DocumentId = cr.DocumentId AND own.PeriodKey = cr.PeriodKey)))
     GROUP BY cr.DocumentId, cr.PeriodKey
    HAVING COUNT(DISTINCT cr.CalculationRunId) > 1
    UNION ALL
    SELECT MIN(cr.Id), cr.PeriodKey, MIN(cr.DocumentId), r.Id,
           CONCAT(N'run period ', r.PeriodKey), COUNT(*)
      FROM cur AS r
      JOIN res AS cr ON cr.CalculationRunId = r.Id AND cr.PeriodKey <> r.PeriodKey
     WHERE r.PeriodKey IS NOT NULL
     GROUP BY r.Id, r.PeriodKey, cr.PeriodKey)
SELECT TOP (@Limit + 1) EntityId, PeriodKey, DocumentId, RunId, Info, Cnt FROM mixed ORDER BY EntityId
OPTION (RECOMPILE);

-- @rule CALC_ORPHAN_CURRENT_RESULT
WITH cur AS (
    SELECT r.Id, r.PeriodKey, r.DocumentId
      FROM calc.CalculationRun AS r
     WHERE r.Status = N'Current' AND r.ProjectId IS NOT NULL AND @CalcSubjectId IS NULL
       AND (@ProjectId IS NULL OR r.ProjectId = @ProjectId)),
size AS (
    SELECT COUNT(*) AS n
      FROM (SELECT TOP (5001) r.Id
              FROM cur AS r
              JOIN calc.CalculationResult AS cr WITH (FORCESEEK (IX_CalculationResult_Run (CalculationRunId))) ON cr.CalculationRunId = r.Id
             WHERE @ProjectId IS NOT NULL) AS few),
res AS (
    SELECT cr.Id, cr.CalculationRunId, cr.DocumentId, cr.PeriodKey, cr.TableInstanceId, cr.SourceRowKey
      FROM calc.CalculationResult AS cr
     WHERE @ProjectId IS NULL OR (SELECT n FROM size) > 5000
    UNION ALL
    SELECT cr.Id, cr.CalculationRunId, cr.DocumentId, cr.PeriodKey, cr.TableInstanceId, cr.SourceRowKey
      FROM cur AS r
      JOIN calc.CalculationResult AS cr WITH (FORCESEEK (IX_CalculationResult_Run (CalculationRunId))) ON cr.CalculationRunId = r.Id
     WHERE @ProjectId IS NOT NULL AND (SELECT n FROM size) <= 5000),
eff AS (
    SELECT cr.Id, cr.CalculationRunId, cr.DocumentId, cr.PeriodKey, cr.TableInstanceId, cr.SourceRowKey
      FROM cur AS r
      JOIN res AS cr ON cr.CalculationRunId = r.Id
     WHERE cr.DocumentId IS NOT NULL
       -- H04: the live rows of an archived month wait for their removal; its tables are gone and nobody reads the rows.
       AND NOT EXISTS (SELECT 1 FROM arc.CalcSnapshotRun AS s JOIN arc.CalcSnapshotPeriod AS m ON m.PeriodKey = s.PeriodKey
                        WHERE s.PeriodKey = cr.PeriodKey AND s.Id = cr.CalculationRunId)
       AND (r.DocumentId = cr.DocumentId
            OR (r.DocumentId IS NULL
                AND NOT EXISTS (SELECT 1 FROM cur AS own WHERE own.DocumentId = cr.DocumentId AND own.PeriodKey = cr.PeriodKey)))),
orphan AS (
    SELECT e.Id, e.CalculationRunId, e.DocumentId, e.PeriodKey,
           CASE WHEN d.Id IS NULL THEN N'document'
                WHEN e.TableInstanceId IS NOT NULL AND (ti.Id IS NULL OR ti.DocumentId <> e.DocumentId) THEN N'instance'
                ELSE N'row' END AS Reason
      FROM eff AS e
      LEFT JOIN doc.Document AS d ON d.Id = e.DocumentId
      LEFT JOIN doc.TableInstance AS ti ON ti.PeriodKey = e.PeriodKey AND ti.Id = e.TableInstanceId
      LEFT JOIN doc.TableRow AS tr
        ON tr.PeriodKey = e.PeriodKey AND tr.TableInstanceId = e.TableInstanceId AND tr.RowKey = e.SourceRowKey
     WHERE d.Id IS NULL
        OR (e.TableInstanceId IS NOT NULL AND (ti.Id IS NULL OR ti.DocumentId <> e.DocumentId))
        OR (e.TableInstanceId IS NOT NULL AND e.SourceRowKey IS NOT NULL
            AND (tr.Id IS NULL OR (tr.IsDeleted = 1 AND (tr.ModifiedAt IS NULL OR tr.ModifiedAt < @GraceBefore)))))
SELECT TOP (@Limit + 1)
       MIN(o.Id) AS EntityId, o.PeriodKey, o.DocumentId, MIN(o.CalculationRunId) AS RunId, o.Reason AS Info, COUNT(*) AS Cnt
  FROM orphan AS o
 GROUP BY o.DocumentId, o.PeriodKey, o.Reason
 ORDER BY MIN(o.Id)
OPTION (RECOMPILE);

-- @rule CALC_DUPLICATE_SOURCE_ROW
SELECT TOP (@Limit + 1)
       CAST(s.CalcSubjectId AS bigint) AS EntityId, MIN(s.PeriodKey) AS PeriodKey, CAST(NULL AS bigint) AS DocumentId,
       CAST(NULL AS bigint) AS RunId, MIN(s.EventId) AS Info, COUNT(*) AS Cnt
  FROM (SELECT sr.CalcSubjectId, sr.EventId, MIN(sr.PeriodKey) AS PeriodKey
          FROM calc.CalcSubjectSourceRow AS sr
         WHERE @ProjectId IS NULL AND (@CalcSubjectId IS NULL OR sr.CalcSubjectId = @CalcSubjectId)
         GROUP BY sr.CalcSubjectId, sr.EventId, sr.SourceTime, sr.ValuesHash
        HAVING COUNT(*) > 1) AS s
 GROUP BY s.CalcSubjectId
 ORDER BY s.CalcSubjectId
OPTION (RECOMPILE);

-- @rule CALC_SUBJECT_FAILED_AFTER_CURRENT
-- The numbers of a subject month come from a run older than its last failed one. A refused run (the period was approved, a newer
-- run is current) is not a failure: rpt.fn_CalcSubjectMonthState decides. An approved month is skipped: its numbers are what the
-- owner approved (the approval now refuses such months, so only older approvals can be here), and nothing can be recalculated
-- until the month is returned to work - the finding would be there every night. The views still name the reason.
SELECT TOP (@Limit + 1)
       CAST(ms.CalcSubjectId AS bigint) AS EntityId, ms.PeriodKey, CAST(NULL AS bigint) AS DocumentId, ms.FailedRunId AS RunId,
       CAST(CONCAT(N'current run ', ms.CurrentRunId) AS nvarchar(400)) AS Info, 1 AS Cnt
  FROM rpt.fn_CalcSubjectMonthState() AS ms
 WHERE ms.FailedRunId > ms.CurrentRunId AND @ProjectId IS NULL
   AND (@CalcSubjectId IS NULL OR ms.CalcSubjectId = @CalcSubjectId)
   AND NOT EXISTS (SELECT 1 FROM calc.CalcSubjectPeriod AS p
                    WHERE p.CalcSubjectId = ms.CalcSubjectId AND p.PeriodKey = ms.PeriodKey AND p.Status = 1)
 ORDER BY ms.CalcSubjectId, ms.PeriodKey
OPTION (RECOMPILE);

-- @rule APPROVED_MONTH_CHANGED
-- A write into an approved month made after the approval, while the approval stands: whatever made it (a person, an import, a
-- source, a permit, a recalculation). One finding per approved sheet and month; the check repairs nothing.
-- What the rules allow is not a finding:
--   * a year sheet (one copy for the year) may get rows after an approval; such a row, its values and its removal stay free;
--   * its value without a month lies in the anchor month and belongs to every month. A person may change it while no approved month
--     depends on it, and this file can not see dependencies - so only a write of a source is reported here, for EVERY approved
--     month of the year older than it.
-- A row whose time is later than the approval with no journal entry since is reported too: a write past the journal. Its time comes
-- from the database clock and the approval from the application clock, hence the minute of tolerance.
WITH app AS (
    SELECT s.Id, s.DocumentId, s.SheetDefId, s.SheetCopyId, s.PeriodKey, s.ApprovedAt, h.Code AS SheetCode, v.Layout
      FROM wf.ApprovalState AS s
      JOIN doc.Document AS d ON d.Id = s.DocumentId
      JOIN cfg.SheetDef AS h ON h.Id = s.SheetDefId
      JOIN cfg.TemplateVersion AS v ON v.Id = h.TemplateVersionId
     WHERE s.Status = 2 AND s.ApprovedAt IS NOT NULL AND v.WorkflowMode = 0 AND @CalcSubjectId IS NULL
       AND (@ProjectId IS NULL OR d.ProjectId = @ProjectId)),
tab AS (
    SELECT a.Id, a.DocumentId, a.SheetCopyId, a.PeriodKey, a.ApprovedAt, a.SheetCode, t.Id AS TableDefId,
           CASE WHEN a.SheetCopyId IS NULL AND (a.Layout = 1 OR t.LayoutKind = 0) THEN 1 ELSE 0 END AS IsYear
      FROM app AS a
      JOIN cfg.TableDef AS t ON t.SheetDefId = a.SheetDefId),
cellHits AS (
    SELECT a.Id, a.DocumentId, a.PeriodKey, a.ApprovedAt, a.SheetCopyId, a.SheetCode, c.PeriodKey AS OwnerPeriod, c.TableRowId, c.RowKey,
           c.ChangedAt, c.Origin, col.IsMonthColumn, col.Code AS ColumnCode, c.ChangedByUserId
      FROM app AS a
      JOIN aud.CellChange AS c
        ON c.DocumentId = a.DocumentId AND c.PeriodKey = a.PeriodKey AND c.ChangedAt > a.ApprovedAt
       AND c.Origin NOT IN (N'CalcError', N'CalcErrorResolved')
       AND ISNULL(c.OldValue, N'') <> ISNULL(c.NewValue, N'')
      JOIN cfg.ColumnDef AS col ON col.Id = c.ColumnDefId
    UNION ALL
    SELECT a.Id, a.DocumentId, a.PeriodKey, a.ApprovedAt, a.SheetCopyId, a.SheetCode, c.PeriodKey, c.TableRowId, c.RowKey,
           c.ChangedAt, c.Origin, col.IsMonthColumn, col.Code AS ColumnCode, c.ChangedByUserId
      FROM app AS a
      JOIN aud.CellChange AS c
        ON c.DocumentId = a.DocumentId AND c.PeriodKey BETWEEN (a.PeriodKey / 100) * 100 AND (a.PeriodKey / 100) * 100 + 99
       AND c.PeriodKey <> a.PeriodKey AND c.ChangedAt > a.ApprovedAt AND c.Origin = N'Integration'
       AND ISNULL(c.OldValue, N'') <> ISNULL(c.NewValue, N'')
      JOIN cfg.ColumnDef AS col ON col.Id = c.ColumnDefId AND col.IsMonthColumn = 0
     WHERE a.SheetCopyId IS NULL),
hits AS (
    SELECT c.Id, c.DocumentId, c.PeriodKey, c.ApprovedAt, c.SheetCode, t.TableDefId, t.IsYear, c.RowKey, c.ChangedAt, c.Origin,
           c.ColumnCode, c.ChangedByUserId
      FROM cellHits AS c
      JOIN doc.TableRow AS r ON r.PeriodKey = c.OwnerPeriod AND r.Id = c.TableRowId
      JOIN doc.TableInstance AS i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
      JOIN tab AS t ON t.Id = c.Id AND t.TableDefId = i.TableDefId
     WHERE ISNULL(i.SheetCopyId, 0) = ISNULL(c.SheetCopyId, 0)
       AND ((c.OwnerPeriod = c.PeriodKey AND (t.IsYear = 0 OR c.IsMonthColumn = 1))
            OR (t.IsYear = 1 AND c.IsMonthColumn = 0 AND c.Origin = N'Integration'))
    UNION ALL
    SELECT t.Id, t.DocumentId, t.PeriodKey, t.ApprovedAt, t.SheetCode, t.TableDefId, t.IsYear, rc.RowKey, rc.ChangedAt, rc.Origin,
           NULL, rc.ChangedByUserId
      FROM tab AS t
      JOIN aud.RowChange AS rc
        ON rc.DocumentId = t.DocumentId AND rc.TableDefId = t.TableDefId AND rc.ChangedAt > t.ApprovedAt
       AND rc.PeriodKey BETWEEN (t.PeriodKey / 100) * 100 AND (t.PeriodKey / 100) * 100 + 99
       AND ((t.IsYear = 0 AND rc.PeriodKey = t.PeriodKey) OR (t.IsYear = 1 AND rc.Action = 2))
      JOIN doc.TableInstance AS i ON i.PeriodKey = rc.PeriodKey AND i.Id = rc.TableInstanceId
     WHERE ISNULL(i.SheetCopyId, 0) = ISNULL(t.SheetCopyId, 0)
    UNION ALL
    SELECT t.Id, t.DocumentId, t.PeriodKey, t.ApprovedAt, t.SheetCode, t.TableDefId, t.IsYear, r.RowKey, r.ModifiedAt, N'not in the journal',
           NULL, NULL
      FROM tab AS t
      JOIN doc.TableInstance AS i
        ON i.PeriodKey = t.PeriodKey AND i.DocumentId = t.DocumentId AND i.TableDefId = t.TableDefId
       AND ISNULL(i.SheetCopyId, 0) = ISNULL(t.SheetCopyId, 0)
      JOIN doc.TableRow AS r
        ON r.PeriodKey = i.PeriodKey AND r.TableInstanceId = i.Id AND r.ModifiedAt > DATEADD(MINUTE, 1, t.ApprovedAt)
     WHERE t.IsYear = 0
       AND NOT EXISTS (SELECT 1 FROM aud.CellChange AS c
                        WHERE c.DocumentId = t.DocumentId AND c.TableRowId = r.Id AND c.ChangedAt > t.ApprovedAt)
       AND NOT EXISTS (SELECT 1 FROM aud.RowChange AS rc
                        WHERE rc.DocumentId = t.DocumentId AND rc.PeriodKey = t.PeriodKey AND rc.TableRowId = r.Id
                          AND rc.ChangedAt > t.ApprovedAt))
SELECT TOP (@Limit + 1)
       x.Id AS EntityId, x.PeriodKey, x.DocumentId, CAST(NULL AS bigint) AS RunId,
       CAST(CONCAT(x.SheetCode, N': ', MIN(CONCAT(CONVERT(nvarchar(19), x.ChangedAt, 120), N' UTC, ', x.Origin, N', ', x.RowKey, N':' + x.ColumnCode, N', ' + u.DisplayName)))
            AS nvarchar(400)) AS Info,
       COUNT(*) AS Cnt
  FROM hits AS x
  LEFT JOIN sec.[User] AS u ON u.Id = x.ChangedByUserId
 WHERE x.IsYear = 0
    OR NOT EXISTS (SELECT 1 FROM aud.RowChange AS late
                    WHERE late.DocumentId = x.DocumentId AND late.TableDefId = x.TableDefId AND late.RowKey = x.RowKey AND late.Action = 1
                      AND late.PeriodKey BETWEEN (x.PeriodKey / 100) * 100 AND (x.PeriodKey / 100) * 100 + 99
                      AND late.ChangedAt > x.ApprovedAt AND late.ChangedAt <= x.ChangedAt)
 GROUP BY x.Id, x.PeriodKey, x.DocumentId, x.SheetCode
 ORDER BY x.Id
OPTION (RECOMPILE);

-- @rule FIELD_ROLE_MISSING
-- A registry the application reads by field roles, without one of them: the header of a published permit type, a registry whose
-- entries are substances of a methodology (without the role the entry code is taken), the NAE tree. A type with only ONE of the
-- two emission tables is reported on its header: the import needs both.
-- Not about numbers of one project or subject: skipped when the pass has such a scope.
-- FOR XML PATH, not STRING_AGG: the oldest supported server is 2016 (D-101).
WITH need AS (
    SELECT t.HeaderRegistryDefId AS RegistryDefId, v.Role
      FROM cfg.PermitTypeDef AS t
     CROSS JOIN (VALUES (N'permit.number'), (N'permit.location'), (N'permit.issueDate'), (N'permit.actualEnd')) AS v (Role)
     WHERE t.Status = 1
    UNION
    SELECT t.RegistryDefId, v.Role
      FROM cfg.PermitTypeTable AS t
      JOIN cfg.PermitTypeDef AS p ON p.Id = t.PermitTypeDefId AND p.Status = 1
      JOIN (VALUES (N'air.sources', N'air.nae'), (N'air.sources', N'air.region'), (N'air.sources', N'air.area'),
                    (N'air.sources', N'air.siteLabel'), (N'air.sources', N'air.productionCode'), (N'air.sources', N'air.sourceName'),
                    (N'air.sources', N'air.quantity'), (N'air.sources', N'air.hoursPerYear'), (N'air.sources', N'air.pointName'),
                    (N'air.sources', N'air.sourceType'), (N'air.sources', N'air.height'), (N'air.sources', N'air.diameter'),
                    (N'air.sources', N'air.velocity'), (N'air.sources', N'air.volume'), (N'air.sources', N'air.temperature'),
                    (N'air.sources', N'air.x1'), (N'air.sources', N'air.y1'), (N'air.sources', N'air.x2'),
                    (N'air.sources', N'air.y2'), (N'air.sourceSubstances', N'air.source'), (N'air.sourceSubstances', N'air.substance'),
                    (N'air.sourceSubstances', N'air.gramsPerSecond'), (N'air.sourceSubstances', N'air.mgPerNm3'), (N'air.sourceSubstances', N'air.tonsPerYear')) AS v (TableRole, Role)
        ON v.TableRole = t.SystemRole
    UNION
    SELECT p.HeaderRegistryDefId, v.Role
      FROM cfg.PermitTypeDef AS p
     CROSS JOIN (VALUES (N'air.sources'), (N'air.sourceSubstances')) AS v (Role)
     WHERE p.Status = 1
       AND EXISTS (SELECT 1 FROM cfg.PermitTypeTable AS t
                    WHERE t.PermitTypeDefId = p.Id AND t.SystemRole IN (N'air.sources', N'air.sourceSubstances'))
       AND NOT EXISTS (SELECT 1 FROM cfg.PermitTypeTable AS t WHERE t.PermitTypeDefId = p.Id AND t.SystemRole = v.Role)
    UNION
    SELECT e.RegistryDefId, N'substance.code'
      FROM (SELECT DISTINCT SubstanceEntryId FROM calc.MethodologySubstance) AS s
      JOIN dic.RegistryEntry AS e ON e.Id = s.SubstanceEntryId
    UNION
    SELECT d.Id, N'nae.code' FROM cfg.RegistryDef AS d WHERE d.SystemRole = N'nae.tree'),
missing AS (
    SELECT d.Id, d.Code, n.Role
      FROM need AS n
      JOIN cfg.RegistryDef AS d ON d.Id = n.RegistryDefId
     WHERE @ProjectId IS NULL AND @CalcSubjectId IS NULL
       AND NOT EXISTS (SELECT 1 FROM cfg.RegistryFieldDef AS f WHERE f.RegistryDefId = d.Id AND f.SystemRole = n.Role))
SELECT TOP (@Limit + 1)
       CAST(m.Id AS bigint) AS EntityId, CAST(NULL AS int) AS PeriodKey, CAST(NULL AS bigint) AS DocumentId, CAST(NULL AS bigint) AS RunId,
       CAST(CONCAT(m.Code, N': ', STUFF((SELECT N', ' + r.Role FROM missing AS r WHERE r.Id = m.Id ORDER BY r.Role
                                            FOR XML PATH(''), TYPE).value(N'.', N'nvarchar(max)'), 1, 2, N'')) AS nvarchar(400)) AS Info,
       COUNT(*) AS Cnt
  FROM missing AS m
 GROUP BY m.Id, m.Code
 ORDER BY m.Id;
