/*
  b14 document-move (D-579, design M6 + review B3): put ONE moved document back exactly as in its pre-image
  (Export-PreImage.sql, side database EcrMovePre_<CorrelationId>). Possible only while the source project exists
  (before the purge, window step W-10). Run ONLY through Move-Document.ps1 -Mode Reverse. One transaction:

    1. calc.FormulaError of the document -> deleted (pre-image rows re-inserted in step 5);
    2. every run of the document that is NOT in the pre-image (W-5 recalculations, the first nightly) is deleted with
       its results, steps, inputs and issues; pre-image runs that D-560 deleted are re-inserted with their ORIGINAL ids
       (IDENTITY_INSERT) and children; surviving pre-image runs get their pre-image ProjectId and Status back;
    3. instances / rows / cells / styles created after the move (owner instances 202602..202611, mirror rows) are
       deleted; cells and styles of the pre-image rows are replaced by the pre-image; row attributes restored;
    4. doc.DocumentPeriodReopen rows created after the move are deleted; doc.CellFormulaOverride is restored like cells;
       approvals, row locks, edit assignments, permit parts/segments, discussions, source links, row windows and waiting values are NOT
       restored - Reverse REFUSES (51839) when any of them changed since the pre-image (Manifest.SideRows, review M-7)
       or differs by content from the post-move state (AC-28);
    5. pre-image calc.FormulaError re-inserted; doc.Document ProjectId / TemplateId back to the pre-image;
    6. checks against dbo.Manifest of the pre-image (cells, cell checksum, runs, results; projectMismatch 0) - any
       difference aborts; aud.SecurityEvent DocumentMoveReversed; report;
    -> COMMIT (Apply) | ROLLBACK (Preview, always).
  Before anything is touched (AC-27, AC-28): the latest move event of the document must be the Apply of this CorrelationId
  (else 51842), and the current state is compared with the post-move state that Apply recorded in the pre-image database
  (Post<doc>_*). Time of the audit rows does not matter (AC-29): whatever differs is work done after the move and would be
  erased - Apply refuses (51840); Preview reports it (ReverseLoss, LostChanges). Per table written here:
    doc.CellValue            input cells (IsCalculated = 0, not empty). A formula output over an input is not user work, unless
                             an input-origin aud.CellChange of that cell was written after the move (AC-30)
    doc.TableRow             removed / changed rows; new live rows, except template rows (RowDefId) and year-table mirrors
                             of a key that was live after the move (both are created by opening a table or recalculating)
    doc.TableInstance        removed / re-pointed; a new one is created by opening a table and carries user work only as rows
    doc.CellStyle, doc.CellFormulaOverride    any difference of content
    doc.DocumentPeriodReopen new reopens whose reason does not start with the W-5 reason (README)
    doc.Document             ProjectId / TemplateId must be those set by the move (51842)
    calc.* (runs, results, steps, inputs, row statuses, issues, FormulaError)   outputs: not compared, recalculated after Reverse
  aud.* rows written by the move stay (immutable journal). Land 96/100 runs superseded after the move are NOT in the
  pre-image: after Reverse recalculate Land 96/100 for 202610/202611 and compare with the baseline (README, R-4).
  ASCII only on purpose.
*/
-- BEGIN PARAMS
DECLARE @RvMode          varchar(10)  = 'Preview';   -- Preview | Apply
DECLARE @RvDocumentId    bigint       = NULL;
DECLARE @RvPreImage      sysname      = NULL;        -- EcrMovePre_<CorrelationId>
DECLARE @RvCorrelationId nvarchar(64) = NULL;
DECLARE @RvUserId        int          = NULL;
DECLARE @RvAllowLive     bit          = 0;
DECLARE @RvApplyToken    varchar(40)  = NULL;
DECLARE @RvAcceptLoss    bit          = 0;           -- AC-24: knowingly overwrite cell changes made after the move
DECLARE @RvReason        nvarchar(1000) = NULL;      -- AC-24: mandatory (>= 10 chars) with @RvAcceptLoss
DECLARE @RvExpectedLost  int          = NULL;        -- AC-31: LostChanges of the Preview; mandatory with @RvAcceptLoss
-- END PARAMS

SET NOCOUNT ON;
SET XACT_ABORT ON;
SET LOCK_TIMEOUT 60000;

IF @RvMode NOT IN ('Preview', 'Apply') THROW 51830, 'Reverse: @RvMode must be Preview or Apply.', 1;
IF DB_NAME() IN (N'ECR', N'FLERT', N'EcrLegacyProd') THROW 51831, 'Reverse: refusing this database.', 1;
IF ISNULL(@RvApplyToken, '') <> 'MOVE-APPLY-v1' THROW 51832, 'Reverse: runs only through Move-Document.ps1.', 1;
IF @RvMode = 'Apply' AND DB_NAME() = N'EcrLandUi' AND @RvAllowLive = 0
    THROW 51833, 'Reverse: refusing to write into the live EcrLandUi without -AllowLive.', 1;
IF @RvDocumentId IS NULL OR @RvUserId IS NULL OR @RvCorrelationId IS NULL
    THROW 51834, 'Reverse: @RvDocumentId, @RvUserId and @RvCorrelationId are required.', 1;
IF @RvAcceptLoss = 1 AND LEN(LTRIM(RTRIM(ISNULL(@RvReason, N'')))) < 10
    THROW 51841, 'Reverse: -AcceptLoss needs a reason (at least 10 characters).', 1;
-- AC-32: the same role as the move itself
IF NOT EXISTS (SELECT 1 FROM sec.RoleAssignment ra JOIN sec.Role r ON r.Id = ra.RoleId
               WHERE ra.UserId = @RvUserId AND r.Code = N'SystemAdministrator' AND (ra.ValidTo IS NULL OR ra.ValidTo > SYSUTCDATETIME()))
    THROW 51817, 'Reverse: @RvUserId must hold the SystemAdministrator role.', 1;
IF @RvPreImage IS NULL OR @RvPreImage NOT LIKE N'EcrMovePre[_]%' OR @RvPreImage LIKE N'%[^A-Za-z0-9_-]%' OR DB_ID(@RvPreImage) IS NULL
    THROW 51835, 'Reverse: pre-image database not found.', 1;

DECLARE @P nvarchar(300) = QUOTENAME(@RvPreImage) + N'.dbo.';
DECLARE @sql nvarchar(max), @n int, @RvProject int, @RvTemplate int, @RvCells int, @RvSum bigint, @RvRuns int, @RvResults int,
        @RvMsg nvarchar(2000), @RvDeletedRuns int = 0, @RvRestoredRuns int = 0, @RvDeletedInstances int = 0,
        @RvDeletedRows int = 0, @RvDeletedReopens int = 0, @RvApprovals int = 0;

SET @sql = N'SELECT @p = d.ProjectId, @t = d.TemplateId FROM ' + @P + N'doc_Document d WHERE d.Id = @d;
             SELECT @c = m.Cells, @s = m.CellChecksum, @r = m.Runs, @x = m.Results FROM ' + @P + N'Manifest m WHERE m.DocumentId = @d;';
EXEC sp_executesql @sql, N'@d bigint, @p int OUTPUT, @t int OUTPUT, @c int OUTPUT, @s bigint OUTPUT, @r int OUTPUT, @x int OUTPUT',
     @d = @RvDocumentId, @p = @RvProject OUTPUT, @t = @RvTemplate OUTPUT, @c = @RvCells OUTPUT, @s = @RvSum OUTPUT,
     @r = @RvRuns OUTPUT, @x = @RvResults OUTPUT;
IF @RvProject IS NULL OR @RvCells IS NULL THROW 51836, 'Reverse: the document is not in this pre-image.', 1;
IF NOT EXISTS (SELECT 1 FROM doc.Project WHERE Id = @RvProject)
    THROW 51837, 'Reverse: the source project no longer exists (purged) - only a full RESTORE can undo the move now.', 1;

CREATE TABLE #RvRun (Id bigint PRIMARY KEY);
CREATE TABLE #RvInst (PeriodKey int NOT NULL, Id bigint NOT NULL, PRIMARY KEY (PeriodKey, Id));
CREATE TABLE #RvRow (PeriodKey int NOT NULL, Id bigint NOT NULL, PRIMARY KEY (PeriodKey, Id));
CREATE TABLE #RvReopen (Id int PRIMARY KEY);
SET @sql = N'INSERT #RvRun SELECT Id FROM ' + @P + N'calc_CalculationRun WHERE DocumentId = @d;
             INSERT #RvInst SELECT PeriodKey, Id FROM ' + @P + N'doc_TableInstance WHERE DocumentId = @d;
             INSERT #RvRow SELECT r.PeriodKey, r.Id FROM ' + @P + N'doc_TableRow r JOIN ' + @P + N'doc_TableInstance i
                    ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId WHERE i.DocumentId = @d;
             INSERT #RvReopen SELECT Id FROM ' + @P + N'doc_DocumentPeriodReopen WHERE DocumentId = @d;';
EXEC sp_executesql @sql, N'@d bigint', @d = @RvDocumentId;

BEGIN TRAN;
SELECT @n = NULL FROM doc.Document WITH (UPDLOCK, HOLDLOCK) WHERE Id = @RvDocumentId;

-- review M-1: the product's edit locks, as in Move-Document.sql (structure, then sheet x copy x period ascending)
DECLARE @RvLock nvarchar(255), @RvRc int;
SET @RvLock = CONCAT(N'ecr:doc-structure:', @RvDocumentId);
EXEC @RvRc = sp_getapplock @Resource = @RvLock, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 60000;
IF @RvRc < 0 THROW 51819, 'Reverse: the document structure is busy (sp_getapplock).', 1;
DECLARE lk CURSOR LOCAL FAST_FORWARD FOR
    SELECT DISTINCT CONCAT(N'ecr:sheet-edit:', @RvDocumentId, N':', td.SheetDefId, N':', ti.PeriodKey,
                           CASE WHEN ti.SheetCopyId IS NULL THEN N'' ELSE CONCAT(N':c', ti.SheetCopyId) END),
           td.SheetDefId, ISNULL(ti.SheetCopyId, 0), ti.PeriodKey
    FROM doc.TableInstance ti JOIN cfg.TableDef td ON td.Id = ti.TableDefId WHERE ti.DocumentId = @RvDocumentId
    ORDER BY td.SheetDefId, ISNULL(ti.SheetCopyId, 0), ti.PeriodKey;
DECLARE @RvS int, @RvC bigint, @RvK int;
OPEN lk; FETCH NEXT FROM lk INTO @RvLock, @RvS, @RvC, @RvK;
WHILE @@FETCH_STATUS = 0
BEGIN
    EXEC @RvRc = sp_getapplock @Resource = @RvLock, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = 60000;
    IF @RvRc < 0 BEGIN SET @RvMsg = CONCAT(N'Reverse: sheet lock busy: ', @RvLock); THROW 51819, @RvMsg, 1; END;
    FETCH NEXT FROM lk INTO @RvLock, @RvS, @RvC, @RvK;
END;
CLOSE lk; DEALLOCATE lk;

-- AC-43: the same queue refusals as Move - a recalculation running or waiting would write into the document while (or right
-- after) Reverse puts the pre-image back. Drain with the worker running, then stop the worker (README).
DECLARE @RvJobs nvarchar(max), @RvJobsN int, @RvDelayed nvarchar(max), @RvDelayedN int = 0;
SELECT @RvJobsN = COUNT(*), @RvJobs = STRING_AGG(CAST(CONCAT(JobId, N' [', State, N', heartbeat ', CONVERT(nvarchar(23), HeartbeatAt, 126), N']') AS nvarchar(max)), N'; ')
FROM itg.JobProgress WHERE State IN (N'Queued', N'Running');
IF OBJECT_ID(N'itg.PendingDelayedJob', N'U') IS NOT NULL
    EXEC sp_executesql N'SELECT @n = COUNT(*), @ids = STRING_AGG(CAST(JobId AS nvarchar(max)), N''; '') FROM itg.PendingDelayedJob;',
         N'@n int OUTPUT, @ids nvarchar(max) OUTPUT', @n = @RvDelayedN OUTPUT, @ids = @RvDelayed OUTPUT;
IF @RvJobsN > 0 OR @RvDelayedN > 0
BEGIN
    SET @RvMsg = LEFT(CONCAT(N'Reverse refused:', CASE WHEN @RvJobsN > 0 THEN CONCAT(N' jobsRunning (', @RvJobsN, N' queued/running job(s): ', LEFT(@RvJobs, 900), N')') END,
                             CASE WHEN @RvDelayedN > 0 THEN CONCAT(N' pendingDelayed (', @RvDelayedN, N' delayed job(s): ', LEFT(@RvDelayed, 900), N')') END), 2000);
    THROW 51810, @RvMsg, 1;
END;

-- AC-27: only a document that IS moved now, by the Apply of this CorrelationId, with its recorded post-move state
DECLARE @RvPost nvarchar(300) = CONCAT(@P, N'Post', @RvDocumentId, N'_'), @RvPostEvent bigint, @RvPostProject int, @RvPostTemplate int, @RvPostCellChange bigint;
IF OBJECT_ID(@RvPost + N'Manifest', N'U') IS NULL
    THROW 51842, 'Reverse refused: the document was not moved with this CorrelationId (no post-move state in the pre-image database).', 1;
SET @sql = N'SELECT @e = EventId, @p = ProjectId, @t = TemplateId, @c = CellChangeId FROM ' + @RvPost + N'Manifest;';
EXEC sp_executesql @sql, N'@e bigint OUTPUT, @p int OUTPUT, @t int OUTPUT, @c bigint OUTPUT',
     @e = @RvPostEvent OUTPUT, @p = @RvPostProject OUTPUT, @t = @RvPostTemplate OUTPUT, @c = @RvPostCellChange OUTPUT;
IF NOT EXISTS (SELECT 1 FROM (
        SELECT TOP (1) e.Id, e.EventType, e.CorrelationId FROM aud.SecurityEvent e
        WHERE e.EventType IN (N'DocumentMovedToProject', N'DocumentMoveReversed')
          AND TRY_CONVERT(bigint, CASE WHEN e.EventType IN (N'DocumentMovedToProject', N'DocumentMoveReversed') THEN JSON_VALUE(e.DetailsJson, '$.documentId') END) = @RvDocumentId
        ORDER BY e.Id DESC) x
    WHERE x.EventType = N'DocumentMovedToProject' AND x.CorrelationId = @RvCorrelationId AND x.Id = @RvPostEvent)
   OR NOT EXISTS (SELECT 1 FROM doc.Document WHERE Id = @RvDocumentId AND ProjectId = @RvPostProject AND TemplateId = @RvPostTemplate)
    THROW 51842, 'Reverse refused: the latest move of the document is not the Apply of this CorrelationId (not moved, already reversed or moved again).', 1;

-- review M-7: rows Reverse does not restore (locks, assignments, permit parts/segments, discussions, source links, row
-- windows, approvals) must be exactly as in the pre-image; any change since the move -> refuse (decide by hand / RESTORE)
DECLARE @SideNow nvarchar(400) = CONCAT(
    (SELECT COUNT(*) FROM doc.RowLock WHERE DocumentId = @RvDocumentId), N'|',
    (SELECT COUNT(*) FROM doc.EditAssignment WHERE DocumentId = @RvDocumentId), N'|',
    (SELECT COUNT(*) FROM doc.CellPermitPart WHERE DocumentId = @RvDocumentId), N'|',
    (SELECT COUNT(*) FROM doc.PermitSegment WHERE DocumentId = @RvDocumentId), N'|',
    (SELECT COUNT(*) FROM doc.TableDiscussion WHERE DocumentId = @RvDocumentId), N'|',
    (SELECT COUNT(*) FROM ext.SourceEventLink l JOIN doc.TableInstance i ON i.PeriodKey = l.PeriodKey AND i.Id = l.TableInstanceId WHERE i.DocumentId = @RvDocumentId), N'|',
    (SELECT COUNT(*) FROM ext.RowWindowValue w JOIN doc.TableInstance i ON i.PeriodKey = w.PeriodKey AND i.Id = w.TableInstanceId WHERE i.DocumentId = @RvDocumentId), N'|',
    (SELECT COUNT(*) FROM ext.CellSourceValue v JOIN doc.TableInstance i ON i.PeriodKey = v.PeriodKey AND i.Id = v.TableInstanceId WHERE i.DocumentId = @RvDocumentId), N'|',
    -- which cells wait, not their values: a new one may hang on an instance that Reverse deletes
    (SELECT CONCAT(COUNT(*), N'/', ISNULL(SUM(CAST(CHECKSUM(PeriodKey, TableInstanceId, RowKey, ColumnDefId, Origin) AS bigint)), 0)) FROM ext.WaitingCellValue WHERE DocumentId = @RvDocumentId), N'|',
    (SELECT COUNT(*) FROM wf.ApprovalState WHERE DocumentId = @RvDocumentId), N'|',
    (SELECT COUNT(*) FROM wf.ApprovalEvent WHERE DocumentId = @RvDocumentId));
DECLARE @SidePre nvarchar(400);
SET @sql = N'SELECT @s = SideRows FROM ' + @P + N'Manifest WHERE DocumentId = @d;';
EXEC sp_executesql @sql, N'@d bigint, @s nvarchar(400) OUTPUT', @d = @RvDocumentId, @s = @SidePre OUTPUT;
IF ISNULL(@SidePre, N'?') <> @SideNow
BEGIN
    SET @RvMsg = CONCAT(N'Reverse refused: approvals, locks, assignments, permit parts, discussions, source links, row windows or waiting values of the document changed since the pre-image (',
                        @SidePre, N' -> ', @SideNow, N'). Decide by hand or RESTORE (separate human word).');
    THROW 51839, @RvMsg, 1;
END;

-- AC-28: the same tables by CONTENT against the post-move state (in-place changes keep the counts above)
DECLARE @Side TABLE (Ord int IDENTITY, Src nvarchar(128), Doc nvarchar(400));
INSERT @Side (Src, Doc) VALUES
    (N'wf.ApprovalState', N's.DocumentId = @d'), (N'wf.ApprovalEvent', N's.DocumentId = @d'), (N'doc.EditAssignment', N's.DocumentId = @d'),
    (N'doc.EditAssignmentRecipient', N'EXISTS (SELECT 1 FROM doc.EditAssignment a WHERE a.Id = s.AssignmentId AND a.DocumentId = @d)'),
    (N'doc.RowLock', N's.DocumentId = @d'), (N'doc.CellPermitPart', N's.DocumentId = @d'), (N'doc.PermitSegment', N's.DocumentId = @d'),
    (N'doc.TableDiscussion', N's.DocumentId = @d'), (N'doc.TableDiscussionMessage', N's.DocumentId = @d'),
    (N'doc.TableDiscussionMention', N's.DocumentId = @d'), (N'doc.DocumentSheet', N's.DocumentId = @d'), (N'calc.SubmissionSnapshot', N's.DocumentId = @d');

-- names and columns of the recorded post-move state; every recorded table must be compared below and vice versa
CREATE TABLE #RvPostCols (Tbl nvarchar(128) COLLATE DATABASE_DEFAULT NOT NULL, Name nvarchar(128) COLLATE DATABASE_DEFAULT NOT NULL);
SET @sql = N'INSERT #RvPostCols (Tbl, Name) SELECT SUBSTRING(o.name, LEN(@pfx) + 1, 128), c.name FROM ' + QUOTENAME(@RvPreImage) + N'.sys.columns c JOIN '
         + QUOTENAME(@RvPreImage) + N'.sys.objects o ON o.object_id = c.object_id WHERE o.type = ''U'' AND LEFT(o.name, LEN(@pfx)) = @pfx;';
DECLARE @RvPfx nvarchar(60) = CONCAT(N'Post', @RvDocumentId, N'_');
EXEC sp_executesql @sql, N'@pfx nvarchar(60)', @pfx = @RvPfx;
DECLARE @RvCompared TABLE (Tbl nvarchar(128) COLLATE DATABASE_DEFAULT PRIMARY KEY);
INSERT @RvCompared SELECT REPLACE(Src, N'.', N'_') FROM @Side;
INSERT @RvCompared VALUES (N'doc_TableInstance'), (N'doc_TableRow'), (N'doc_CellValue'), (N'doc_CellStyle'), (N'doc_CellFormulaOverride'),
                          (N'doc_DocumentPeriodReopen'), (N'Manifest');
IF EXISTS (SELECT Tbl FROM #RvPostCols EXCEPT SELECT Tbl FROM @RvCompared) OR EXISTS (SELECT Tbl FROM @RvCompared EXCEPT SELECT Tbl FROM #RvPostCols)
    THROW 51842, 'Reverse refused: the recorded post-move state does not hold exactly the tables Reverse compares.', 1;

DECLARE @sOrd int = 1, @sMax int = (SELECT MAX(Ord) FROM @Side), @sSrc nvarchar(128), @sDoc nvarchar(400), @sCols nvarchar(max), @sDiff int, @sAll nvarchar(1500) = N'';
WHILE @sOrd <= @sMax
BEGIN
    SELECT @sSrc = Src, @sDoc = Doc FROM @Side WHERE Ord = @sOrd;
    SELECT @sCols = STRING_AGG(CAST(N's.' + QUOTENAME(c.name) AS nvarchar(max)), N', ') WITHIN GROUP (ORDER BY c.column_id)
    FROM sys.columns c WHERE c.object_id = OBJECT_ID(@sSrc) AND c.name IN (SELECT Name FROM #RvPostCols WHERE Tbl = REPLACE(@sSrc, N'.', N'_'));
    SET @sql = N'SELECT @n = (SELECT COUNT(*) FROM (SELECT ' + @sCols + N' FROM ' + @sSrc + N' s WHERE ' + @sDoc + N' EXCEPT SELECT ' + @sCols + N' FROM ' + @RvPost + REPLACE(@sSrc, N'.', N'_') + N' s) a)'
             + N' + (SELECT COUNT(*) FROM (SELECT ' + @sCols + N' FROM ' + @RvPost + REPLACE(@sSrc, N'.', N'_') + N' s EXCEPT SELECT ' + @sCols + N' FROM ' + @sSrc + N' s WHERE ' + @sDoc + N') b);';
    EXEC sp_executesql @sql, N'@d bigint, @n int OUTPUT', @d = @RvDocumentId, @n = @sDiff OUTPUT;
    IF @sDiff > 0 SET @sAll = CONCAT(@sAll, CASE WHEN @sAll = N'' THEN N'' ELSE N', ' END, @sSrc, N' ', @sDiff);
    SET @sOrd += 1;
END;
IF @sAll <> N''
BEGIN
    SET @RvMsg = CONCAT(N'Reverse refused: changed in place since the move: ', @sAll, N'. Decide by hand or RESTORE (separate human word).');
    THROW 51839, @RvMsg, 1;
END;

-- AC-24, AC-28..AC-31: what Reverse would erase = current state against the post-move state
CREATE TABLE #RvLoss (Kind varchar(20) COLLATE DATABASE_DEFAULT NOT NULL, PeriodKey int NULL, TableRowId bigint NULL, ColumnDefId int NULL, Detail nvarchar(400) COLLATE DATABASE_DEFAULT NULL);
DECLARE @RvNowRow nvarchar(400) = N'EXISTS (SELECT 1 FROM doc.TableRow r JOIN doc.TableInstance i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId WHERE r.PeriodKey = s.PeriodKey AND r.Id = s.TableRowId AND i.DocumentId = @d)',
        @RvVals nvarchar(400) = N'{x}.ValueString, {x}.ValueNumeric, {x}.ValueDate, {x}.ValueBool, {x}.ValueRegistryEntryId, {x}.ValueUnitId';

-- cells (a blank cell in a row added and deleted again after the move is not work)
SET @sql = N'
INSERT #RvLoss (Kind, PeriodKey, TableRowId, ColumnDefId)
SELECT CASE WHEN p.TableRowId IS NULL THEN ''cellAdded'' WHEN n.TableRowId IS NULL THEN ''cellRemoved'' ELSE ''cellChanged'' END,
       COALESCE(n.PeriodKey, p.PeriodKey), COALESCE(n.TableRowId, p.TableRowId), COALESCE(n.ColumnDefId, p.ColumnDefId)
FROM (SELECT * FROM ' + @RvPost + N'doc_CellValue WHERE IsCalculated = 0 AND IsEmpty = 0) p
FULL JOIN (SELECT s.* FROM doc.CellValue s WHERE s.IsCalculated = 0 AND s.IsEmpty = 0 AND ' + @RvNowRow + N') n
       ON n.PeriodKey = p.PeriodKey AND n.TableRowId = p.TableRowId AND n.ColumnDefId = p.ColumnDefId
WHERE (p.TableRowId IS NULL AND EXISTS (SELECT 1 FROM doc.TableRow r WHERE r.PeriodKey = n.PeriodKey AND r.Id = n.TableRowId AND r.IsDeleted = 0))
   OR (p.TableRowId IS NOT NULL AND n.TableRowId IS NOT NULL AND NOT EXISTS (SELECT ' + REPLACE(@RvVals, N'{x}', N'p') + N' INTERSECT SELECT ' + REPLACE(@RvVals, N'{x}', N'n') + N'))
   OR (n.TableRowId IS NULL AND NOT (EXISTS (SELECT 1 FROM doc.CellValue c WHERE c.PeriodKey = p.PeriodKey AND c.TableRowId = p.TableRowId AND c.ColumnDefId = p.ColumnDefId AND c.IsCalculated = 1)
         AND NOT EXISTS (SELECT 1 FROM aud.CellChange a WHERE a.DocumentId = @d AND a.Id > @w AND a.PeriodKey = p.PeriodKey AND a.TableRowId = p.TableRowId
                         AND a.ColumnDefId = p.ColumnDefId AND a.Origin NOT IN (N''Recalculation'', N''CalcError'', N''CalcErrorResolved''))));';
EXEC sp_executesql @sql, N'@d bigint, @w bigint', @d = @RvDocumentId, @w = @RvPostCellChange;

-- rows
SET @sql = N'
INSERT #RvLoss (Kind, PeriodKey, TableRowId, Detail)
SELECT CASE WHEN n.Id IS NULL THEN ''rowRemoved'' ELSE ''rowChanged'' END, p.PeriodKey, p.Id, p.RowKey
FROM ' + @RvPost + N'doc_TableRow p LEFT JOIN doc.TableRow n ON n.PeriodKey = p.PeriodKey AND n.Id = p.Id
WHERE n.Id IS NULL OR NOT EXISTS (SELECT p.TableInstanceId, p.RowKey, p.RowDefId, p.Ordinal, p.IsDeleted, p.IsOrphaned, p.OrphanedAt
                                  INTERSECT SELECT n.TableInstanceId, n.RowKey, n.RowDefId, n.Ordinal, n.IsDeleted, n.IsOrphaned, n.OrphanedAt);
INSERT #RvLoss (Kind, PeriodKey, TableRowId, Detail)
SELECT ''rowAdded'', n.PeriodKey, n.Id, n.RowKey
FROM doc.TableRow n JOIN doc.TableInstance i ON i.PeriodKey = n.PeriodKey AND i.Id = n.TableInstanceId
JOIN cfg.TableDef td ON td.Id = i.TableDefId JOIN cfg.SheetDef sd ON sd.Id = td.SheetDefId JOIN cfg.TemplateVersion tv ON tv.Id = sd.TemplateVersionId
WHERE i.DocumentId = @d AND n.IsDeleted = 0 AND n.RowDefId IS NULL
  AND NOT EXISTS (SELECT 1 FROM ' + @RvPost + N'doc_TableRow p WHERE p.PeriodKey = n.PeriodKey AND p.Id = n.Id)
  AND NOT ((td.LayoutKind = 0 OR tv.Layout = 1) AND i.SheetCopyId IS NULL
           AND EXISTS (SELECT 1 FROM ' + @RvPost + N'doc_TableRow p JOIN ' + @RvPost + N'doc_TableInstance pi ON pi.PeriodKey = p.PeriodKey AND pi.Id = p.TableInstanceId
                       WHERE pi.TableDefId = i.TableDefId AND pi.SheetCopyId IS NULL AND p.PeriodKey / 100 = n.PeriodKey / 100 AND p.RowKey = n.RowKey AND p.IsDeleted = 0));
INSERT #RvLoss (Kind, PeriodKey, Detail)
SELECT CASE WHEN n.Id IS NULL THEN ''instanceRemoved'' ELSE ''instanceChanged'' END, p.PeriodKey, CONCAT(N''table '', p.TableDefId)
FROM ' + @RvPost + N'doc_TableInstance p LEFT JOIN doc.TableInstance n ON n.PeriodKey = p.PeriodKey AND n.Id = p.Id
WHERE n.Id IS NULL OR NOT EXISTS (SELECT p.DocumentId, p.TableDefId, p.SheetCopyId INTERSECT SELECT n.DocumentId, n.TableDefId, n.SheetCopyId);';
EXEC sp_executesql @sql, N'@d bigint', @d = @RvDocumentId;

-- cell styles and manual values instead of a formula
SET @sql = N'
INSERT #RvLoss (Kind, PeriodKey, TableRowId, ColumnDefId)
SELECT ''style'', COALESCE(n.PeriodKey, p.PeriodKey), COALESCE(n.TableRowId, p.TableRowId), COALESCE(n.ColumnDefId, p.ColumnDefId)
FROM ' + @RvPost + N'doc_CellStyle p FULL JOIN (SELECT s.* FROM doc.CellStyle s WHERE ' + @RvNowRow + N') n
  ON n.PeriodKey = p.PeriodKey AND n.TableRowId = p.TableRowId AND n.ColumnDefId = p.ColumnDefId
WHERE p.TableRowId IS NULL OR n.TableRowId IS NULL
   OR NOT EXISTS (SELECT p.BackgroundHex, p.ForegroundHex, p.IsBold INTERSECT SELECT n.BackgroundHex, n.ForegroundHex, n.IsBold);
INSERT #RvLoss (Kind, PeriodKey, TableRowId, ColumnDefId)
SELECT ''formulaOverride'', COALESCE(n.PeriodKey, p.PeriodKey), COALESCE(n.TableRowId, p.TableRowId), COALESCE(n.ColumnDefId, p.ColumnDefId)
FROM ' + @RvPost + N'doc_CellFormulaOverride p
FULL JOIN (SELECT o.* FROM doc.CellFormulaOverride o JOIN doc.TableInstance i ON i.PeriodKey = o.PeriodKey AND i.Id = o.TableInstanceId WHERE i.DocumentId = @d) n
  ON n.PeriodKey = p.PeriodKey AND n.TableRowId = p.TableRowId AND n.ColumnDefId = p.ColumnDefId
WHERE p.TableRowId IS NULL OR n.TableRowId IS NULL
   OR NOT EXISTS (SELECT p.TableInstanceId, p.Reason, p.SetByUserId, p.SetAt INTERSECT SELECT n.TableInstanceId, n.Reason, n.SetByUserId, n.SetAt);
INSERT #RvLoss (Kind, PeriodKey, Detail)
SELECT ''reopen'', n.PeriodKey, LEFT(n.Reason, 400) FROM doc.DocumentPeriodReopen n
WHERE n.DocumentId = @d AND n.Reason NOT LIKE N''b14 move: recalc%'' AND NOT EXISTS (SELECT 1 FROM ' + @RvPost + N'doc_DocumentPeriodReopen p WHERE p.Id = n.Id);';
EXEC sp_executesql @sql, N'@d bigint', @d = @RvDocumentId;

DECLARE @RvLost int = (SELECT COUNT(*) FROM #RvLoss), @RvLostKinds nvarchar(400), @RvLostFirst nvarchar(1000);
SELECT @RvLostKinds = STRING_AGG(CONCAT(x.Kind, N' ', x.N), N', ') WITHIN GROUP (ORDER BY x.Kind) FROM (SELECT Kind, COUNT(*) AS N FROM #RvLoss GROUP BY Kind) x;
IF @RvMode = 'Apply' AND @RvLost > 0 AND @RvAcceptLoss = 0
BEGIN
    SELECT @RvLostFirst = STRING_AGG(CONCAT(x.Kind, N' ', x.PeriodKey, N'/', x.TableRowId, N'/', x.ColumnDefId, N' ', LEFT(x.Detail, 60)), N'; ')
    FROM (SELECT TOP (5) * FROM #RvLoss ORDER BY Kind, PeriodKey, TableRowId, ColumnDefId) x;
    SET @RvMsg = CONCAT(N'Reverse refused: ', @RvLost, N' change(s) made after the move would be erased (', @RvLostKinds, N'): ', @RvLostFirst,
                        N'. Review them in -ReversePreview (ReverseLoss), or pass -AcceptLoss -ExpectedLostChanges ', @RvLost, N' -Reason.');
    THROW 51840, @RvMsg, 1;
END;
IF @RvMode = 'Apply' AND @RvAcceptLoss = 1 AND ISNULL(@RvExpectedLost, -1) <> @RvLost
BEGIN
    SET @RvMsg = CONCAT(N'Reverse refused: ', @RvLost, N' change(s) would be erased (', @RvLostKinds, N'), -ExpectedLostChanges is ',
                        ISNULL(CONVERT(nvarchar(20), @RvExpectedLost), N'not given'), N' - run -ReversePreview again.');
    THROW 51843, @RvMsg, 1;
END;
-- 1. formula errors of the document (re-inserted from the pre-image in step 5)
DELETE FROM calc.FormulaError WHERE DocumentId = @RvDocumentId;

-- 2. runs: post-move runs out, pre-image runs back (original ids)
DECLARE @Post TABLE (Id bigint PRIMARY KEY);
INSERT @Post SELECT r.Id FROM calc.CalculationRun r WHERE r.DocumentId = @RvDocumentId AND NOT EXISTS (SELECT 1 FROM #RvRun x WHERE x.Id = r.Id);
DELETE FROM calc.CalculationStep WHERE CalculationRunId IN (SELECT Id FROM @Post);
DELETE FROM calc.CalculationInput WHERE CalculationRunId IN (SELECT Id FROM @Post);
DELETE FROM calc.CalculationRowStatus WHERE CalculationRunId IN (SELECT Id FROM @Post);
DELETE FROM calc.CalculationIssue WHERE CalculationRunId IN (SELECT Id FROM @Post);
DELETE FROM calc.CalculationResult WHERE CalculationRunId IN (SELECT Id FROM @Post);
DELETE FROM calc.CalculationRun WHERE Id IN (SELECT Id FROM @Post);
SET @RvDeletedRuns = @@ROWCOUNT;

SET @sql = N'UPDATE r SET ProjectId = p.ProjectId, Status = p.Status FROM calc.CalculationRun r JOIN ' + @P + N'calc_CalculationRun p ON p.Id = r.Id WHERE p.DocumentId = @d;';
EXEC sp_executesql @sql, N'@d bigint', @d = @RvDocumentId;

-- generic "insert what is missing" from the pre-image: (target, pre-image table, key join, identity)
DECLARE @Plan TABLE (Ord int IDENTITY, Tgt nvarchar(128), Pre nvarchar(128), KeyJoin nvarchar(400), HasIdentity bit);
INSERT @Plan (Tgt, Pre, KeyJoin, HasIdentity) VALUES
    (N'calc.CalculationRun',    N'calc_CalculationRun',    N't.Id = p.Id', 1),
    (N'calc.CalculationResult', N'calc_CalculationResult', N't.PeriodKey = p.PeriodKey AND t.Id = p.Id', 0),
    (N'calc.CalculationStep',   N'calc_CalculationStep',   N't.PeriodKey = p.PeriodKey AND t.Id = p.Id', 0),
    (N'calc.CalculationInput',  N'calc_CalculationInput',  N't.PeriodKey = p.PeriodKey AND t.Id = p.Id', 0),
    (N'calc.CalculationRowStatus', N'calc_CalculationRowStatus', N't.CalculationRunId = p.CalculationRunId AND t.TableInstanceId = p.TableInstanceId AND t.RowKey = p.RowKey AND t.MethodologyId = p.MethodologyId', 0),
    (N'calc.CalculationIssue',  N'calc_CalculationIssue',  N't.Id = p.Id', 1);

DECLARE @ord int = 1, @max int, @tgt nvarchar(128), @pre nvarchar(128), @key nvarchar(400), @ident bit, @cols nvarchar(max);

-- 3. cells: instances and rows created after the move out; pre-image rows get their cells and styles back
DECLARE @PostInst TABLE (PeriodKey int, Id bigint, PRIMARY KEY (PeriodKey, Id));
INSERT @PostInst SELECT i.PeriodKey, i.Id FROM doc.TableInstance i
WHERE i.DocumentId = @RvDocumentId AND NOT EXISTS (SELECT 1 FROM #RvInst x WHERE x.PeriodKey = i.PeriodKey AND x.Id = i.Id);
DECLARE @PostRow TABLE (PeriodKey int, Id bigint, PRIMARY KEY (PeriodKey, Id));
INSERT @PostRow SELECT r.PeriodKey, r.Id FROM doc.TableRow r JOIN doc.TableInstance i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId
WHERE i.DocumentId = @RvDocumentId AND NOT EXISTS (SELECT 1 FROM #RvRow x WHERE x.PeriodKey = r.PeriodKey AND x.Id = r.Id);

DELETE o FROM doc.CellFormulaOverride o JOIN doc.TableInstance i ON i.PeriodKey = o.PeriodKey AND i.Id = o.TableInstanceId WHERE i.DocumentId = @RvDocumentId;
DELETE cs FROM doc.CellStyle cs JOIN @PostRow x ON x.PeriodKey = cs.PeriodKey AND x.Id = cs.TableRowId;
DELETE cv FROM doc.CellValue cv JOIN @PostRow x ON x.PeriodKey = cv.PeriodKey AND x.Id = cv.TableRowId;
DELETE cs FROM doc.CellStyle cs JOIN #RvRow x ON x.PeriodKey = cs.PeriodKey AND x.Id = cs.TableRowId;
DELETE cv FROM doc.CellValue cv JOIN #RvRow x ON x.PeriodKey = cv.PeriodKey AND x.Id = cv.TableRowId;
DELETE r FROM doc.TableRow r JOIN @PostRow x ON x.PeriodKey = r.PeriodKey AND x.Id = r.Id;
SET @RvDeletedRows = @@ROWCOUNT;
DELETE i FROM doc.TableInstance i JOIN @PostInst x ON x.PeriodKey = i.PeriodKey AND x.Id = i.Id;
SET @RvDeletedInstances = @@ROWCOUNT;

SET @sql = N'UPDATE r SET RowKey = p.RowKey, RowDefId = p.RowDefId, Ordinal = p.Ordinal, IsDeleted = p.IsDeleted, IsOrphaned = p.IsOrphaned,
                    OrphanedAt = p.OrphanedAt, ModifiedAt = p.ModifiedAt
             FROM doc.TableRow r JOIN ' + @P + N'doc_TableRow p ON p.PeriodKey = r.PeriodKey AND p.Id = r.Id
             WHERE EXISTS (SELECT 1 FROM #RvRow x WHERE x.PeriodKey = p.PeriodKey AND x.Id = p.Id);';
EXEC (@sql);

INSERT @Plan (Tgt, Pre, KeyJoin, HasIdentity) VALUES
    (N'doc.TableInstance', N'doc_TableInstance', N't.PeriodKey = p.PeriodKey AND t.Id = p.Id', 0),
    (N'doc.TableRow',      N'doc_TableRow',      N't.PeriodKey = p.PeriodKey AND t.Id = p.Id', 0),
    (N'doc.CellValue',     N'doc_CellValue',     N't.PeriodKey = p.PeriodKey AND t.TableRowId = p.TableRowId AND t.ColumnDefId = p.ColumnDefId', 0),
    (N'doc.CellStyle',     N'doc_CellStyle',     N't.PeriodKey = p.PeriodKey AND t.TableRowId = p.TableRowId AND t.ColumnDefId = p.ColumnDefId', 0),
    (N'doc.CellFormulaOverride', N'doc_CellFormulaOverride', N't.PeriodKey = p.PeriodKey AND t.TableRowId = p.TableRowId AND t.ColumnDefId = p.ColumnDefId', 0),
    (N'calc.FormulaError', N'calc_FormulaError', N't.Id = p.Id', 1);

-- column names of the pre-image tables (sys.columns of THAT database; OBJECT_ID with a 3-part name)
CREATE TABLE #RvPreCols (Tbl nvarchar(128) COLLATE DATABASE_DEFAULT NOT NULL, Name nvarchar(128) COLLATE DATABASE_DEFAULT NOT NULL);
SET @sql = N'INSERT #RvPreCols (Tbl, Name) SELECT o.name, c.name FROM ' + QUOTENAME(@RvPreImage) + N'.sys.columns c JOIN '
         + QUOTENAME(@RvPreImage) + N'.sys.objects o ON o.object_id = c.object_id WHERE o.type = ''U'';';
EXEC (@sql);
SELECT @max = MAX(Ord) FROM @Plan;
WHILE @ord <= @max
BEGIN
    SELECT @tgt = Tgt, @pre = Pre, @key = KeyJoin, @ident = HasIdentity FROM @Plan WHERE Ord = @ord;
    SELECT @cols = STRING_AGG(CAST(QUOTENAME(c.name) AS nvarchar(max)), N', ') WITHIN GROUP (ORDER BY c.column_id)
    FROM sys.columns c JOIN sys.types ty ON ty.user_type_id = c.user_type_id
    WHERE c.object_id = OBJECT_ID(@tgt) AND c.is_computed = 0 AND ty.name <> N'timestamp'
      AND c.name IN (SELECT Name FROM #RvPreCols WHERE Tbl = @pre);
    SET @sql = CASE WHEN @ident = 1 THEN N'SET IDENTITY_INSERT ' + @tgt + N' ON; ' ELSE N'' END
        + N'INSERT ' + @tgt + N' (' + @cols + N') SELECT ' + REPLACE(@cols, N'[', N'p.[') + N' FROM ' + @P + QUOTENAME(@pre) + N' p'
        + N' WHERE NOT EXISTS (SELECT 1 FROM ' + @tgt + N' t WHERE ' + @key + N')'
        + CASE WHEN @pre IN (N'calc_CalculationRun', N'calc_FormulaError', N'doc_TableInstance') THEN N' AND p.DocumentId = @d'
               WHEN @pre LIKE N'calc[_]%' THEN N' AND p.CalculationRunId IN (SELECT Id FROM #RvRun)'
               WHEN @pre = N'doc_TableRow' THEN N' AND EXISTS (SELECT 1 FROM #RvRow x WHERE x.PeriodKey = p.PeriodKey AND x.Id = p.Id)'
               WHEN @pre IN (N'doc_CellValue', N'doc_CellStyle', N'doc_CellFormulaOverride') THEN N' AND EXISTS (SELECT 1 FROM #RvRow x WHERE x.PeriodKey = p.PeriodKey AND x.Id = p.TableRowId)'
               ELSE N'' END
        + N'; SET @n = @@ROWCOUNT;'
        + CASE WHEN @ident = 1 THEN N' SET IDENTITY_INSERT ' + @tgt + N' OFF;' ELSE N'' END;
    EXEC sp_executesql @sql, N'@d bigint, @n int OUTPUT', @d = @RvDocumentId, @n = @n OUTPUT;
    IF @pre = N'calc_CalculationRun' SET @RvRestoredRuns = @n;
    SET @ord += 1;
END;

-- 4. document reopens created after the move
DELETE FROM doc.DocumentPeriodReopen WHERE DocumentId = @RvDocumentId AND Id NOT IN (SELECT Id FROM #RvReopen);
SET @RvDeletedReopens = @@ROWCOUNT;
SET @sql = N'SELECT @n = (SELECT COUNT(*) FROM wf.ApprovalState s WHERE s.DocumentId = @d AND NOT EXISTS (SELECT 1 FROM ' + @P + N'wf_ApprovalState p WHERE p.Id = s.Id))
                       + (SELECT COUNT(*) FROM wf.ApprovalEvent e WHERE e.DocumentId = @d AND NOT EXISTS (SELECT 1 FROM ' + @P + N'wf_ApprovalEvent p WHERE p.Id = e.Id));';
EXEC sp_executesql @sql, N'@d bigint, @n int OUTPUT', @d = @RvDocumentId, @n = @RvApprovals OUTPUT;

-- 5. the document itself
UPDATE doc.Document SET ProjectId = @RvProject, TemplateId = @RvTemplate WHERE Id = @RvDocumentId;

-- 6. checks against the manifest
DECLARE @Cells int, @Sum bigint, @Runs int, @Results int, @Mismatch int;
SELECT @Cells = COUNT(*), @Sum = ISNULL(SUM(CAST(CHECKSUM(cv.PeriodKey, cv.TableRowId, cv.ColumnDefId, cv.ValueString, cv.ValueNumeric, cv.ValueDate,
                                cv.ValueBool, cv.ValueRegistryEntryId, cv.ValueUnitId, cv.IsCalculated, cv.IsEmpty) AS bigint)), 0)
FROM doc.CellValue cv JOIN doc.TableRow r ON r.PeriodKey = cv.PeriodKey AND r.Id = cv.TableRowId
JOIN doc.TableInstance i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId WHERE i.DocumentId = @RvDocumentId;
SELECT @Runs = COUNT(*) FROM calc.CalculationRun WHERE DocumentId = @RvDocumentId;
SELECT @Results = COUNT(*) FROM calc.CalculationResult x JOIN calc.CalculationRun r ON r.Id = x.CalculationRunId WHERE r.DocumentId = @RvDocumentId;
DECLARE @RvStatuses int, @RvStatusesNow int = (SELECT COUNT(*) FROM calc.CalculationRowStatus x JOIN calc.CalculationRun r ON r.Id = x.CalculationRunId WHERE r.DocumentId = @RvDocumentId);
SET @sql = N'SELECT @n = RowStatuses FROM ' + @P + N'Manifest WHERE DocumentId = @d;';
EXEC sp_executesql @sql, N'@d bigint, @n int OUTPUT', @d = @RvDocumentId, @n = @RvStatuses OUTPUT;
SELECT @Mismatch = COUNT(*) FROM calc.CalculationRun r JOIN doc.Document d ON d.Id = r.DocumentId WHERE r.ProjectId <> d.ProjectId;

IF @Cells <> @RvCells OR @Sum <> @RvSum OR @Runs <> @RvRuns OR @Results <> @RvResults OR @RvStatusesNow <> ISNULL(@RvStatuses, -1) OR @Mismatch <> 0
BEGIN
    SET @RvMsg = CONCAT(N'Reverse: state differs from the pre-image (cells ', @Cells, N'/', @RvCells, N', checksum ', @Sum, N'/', @RvSum,
                        N', runs ', @Runs, N'/', @RvRuns, N', results ', @Results, N'/', @RvResults, N', rowStatuses ', @RvStatusesNow, N'/', @RvStatuses, N', projectMismatch ', @Mismatch, N'); nothing changed.');
    THROW 51838, @RvMsg, 1;
END;

INSERT aud.SecurityEvent (ChangedAt, EventType, TargetUserId, TargetRoleId, DetailsJson, ChangedByUserId, CorrelationId)
SELECT CONVERT(datetime2(3), SYSUTCDATETIME()), N'DocumentMoveReversed', NULL, NULL,
       (SELECT documentId = @RvDocumentId, toProjectId = @RvProject, preImage = @RvPreImage, deletedRuns = @RvDeletedRuns,
               restoredRuns = @RvRestoredRuns, deletedInstances = @RvDeletedInstances, deletedRows = @RvDeletedRows,
               deletedReopens = @RvDeletedReopens, correlationId = @RvCorrelationId,
               acceptLoss = @RvAcceptLoss, acceptLossReason = CASE WHEN @RvAcceptLoss = 1 THEN @RvReason END,
               lostChanges = @RvLost, lostKinds = @RvLostKinds
               FOR JSON PATH, WITHOUT_ARRAY_WRAPPER),
       @RvUserId, @RvCorrelationId;

SELECT TOP (500) ReverseLoss = Kind, PeriodKey, TableRowId, ColumnDefId, Detail FROM #RvLoss ORDER BY Kind, PeriodKey, TableRowId, ColumnDefId;

SELECT ReverseReport = @RvMode, DocumentId = @RvDocumentId, ProjectId = @RvProject, TemplateId = @RvTemplate,
       DeletedRuns = @RvDeletedRuns, RestoredRuns = @RvRestoredRuns, DeletedInstances = @RvDeletedInstances, DeletedRows = @RvDeletedRows,
       DeletedReopens = @RvDeletedReopens, ApprovalsSinceMove = @RvApprovals, Cells = @Cells, CellChecksum = @Sum, Runs = @Runs,
       Results = @Results, ProjectMismatch = @Mismatch, LostChanges = @RvLost, LostKinds = @RvLostKinds,
       Verdict = CASE WHEN @RvLost = 0 THEN N'no user work after the move' WHEN @RvMode = 'Apply' THEN N'user work erased (accepted)'
                      ELSE N'Apply REFUSES (51840) without -AcceptLoss -ExpectedLostChanges -Reason' END;

IF @RvMode = 'Apply' COMMIT; ELSE ROLLBACK;
