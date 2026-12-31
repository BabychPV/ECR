/*
  b14 document-move (D-579, P-1125-ONEPROJ): move ONE document to another project of the same year.
  One-off, rehearsed, run ONLY through Move-Document.ps1 (it substitutes the parameter block below and the
  Q-17 placeholder, and supplies @MvApplyToken after all safeguards passed). One sqlcmd session, one transaction:

    BEGIN TRAN -> locks -> blockers -> pre-state -> re-key (doc.Document + ALL calc.CalculationRun of the document)
      -> Q-17 Apply for this document against the TARGET calendar (@WriteLocked = 1: closed target months are written
         as a system relocation) -> removal of the non-owner month copies (only where equal to the owner, else abort)
      -> checks (Q-17 conflicts 0, owner = pre-state, no non-owner copies, projectMismatch 0)
      -> aud.SecurityEvent DocumentMovedToProject -> report
    -> COMMIT (Apply) | ROLLBACK (Preview, ALWAYS - enforced here, not by a flag of the wrapper).

  So Preview reports the real post-move state with the target calendar. Preview takes the same locks and consumes
  sequence values (doc.TableInstanceSeq / doc.TableRowSeq): run it with the worker stopped (window step W-2).

  Refusals (THROW 51810, message lists the codes; result set "blockers" before it): jobsRunning, archived,
  sameProject, otherYear, templateNotInTarget, versionMismatch, singleDocument, keyClash, periodMissing,
  workflowKindMismatch, columnRenames, projectRuns; v2 (30.11): pendingDelayed, unknownReference, instanceBound,
  documentLimit (instead of singleDocument once cfg.Template.MaxDocumentsPerProject exists); AC-42: ownerAccess, directReference;
  waitingValues (values of a source that wait in a month column which the relocation moves to another period; the text is in the language
  of @MvUserId; every other waiting value goes with the document, checked by 51844). After Q-17: q17Conflicts (51811), copyDiffers (51812),
  ownerMismatch (51813), projectMismatch (51814).

  Result sets (success): 1..5 = Q-17 (totals, per document, conflicts, noPeriodRow, lockedTargets),
  6 = MoveReport (one row), 7 = rightsDelta (users losing / gaining project access).
  ASCII only on purpose (sqlcmd / SqlClient / PowerShell 5.1 read it without BOM).
*/
-- BEGIN PARAMS
DECLARE @MvMode              varchar(10)    = 'Preview';   -- Preview | Apply
DECLARE @MvDocumentId        bigint         = NULL;
DECLARE @MvTargetProjectCode nvarchar(64)   = NULL;
DECLARE @MvCorrelationId     nvarchar(64)   = NULL;
DECLARE @MvReason            nvarchar(1000) = NULL;
DECLARE @MvUserId            int            = NULL;
DECLARE @MvAllowLive         bit            = 0;           -- only Move-Document.ps1 -AllowLive raises it
DECLARE @MvApplyToken        varchar(40)    = NULL;        -- only Move-Document.ps1 knows it
DECLARE @MvPreImage          sysname        = NULL;        -- EcrMovePre_<CorrelationId>: Apply compares the document with it
DECLARE @MvLockTimeout       int            = 60000;       -- ms for the product's edit locks (sp_getapplock)
-- END PARAMS

SET NOCOUNT ON;
SET XACT_ABORT ON;
SET LOCK_TIMEOUT 60000;

IF @MvMode NOT IN ('Preview', 'Apply') THROW 51801, 'Move: @MvMode must be Preview or Apply.', 1;
IF DB_NAME() IN (N'ECR', N'FLERT', N'EcrLegacyProd') THROW 51802, 'Move: refusing this database (legacy / foreign).', 1;
IF ISNULL(@MvApplyToken, '') <> 'MOVE-APPLY-v1' THROW 51803, 'Move: runs only through Move-Document.ps1.', 1;
IF @MvMode = 'Apply' AND DB_NAME() = N'EcrLandUi' AND @MvAllowLive = 0
    THROW 51804, 'Move: refusing to write into the live EcrLandUi without -AllowLive (human decision).', 1;
IF @MvDocumentId IS NULL OR @MvTargetProjectCode IS NULL OR @MvUserId IS NULL OR @MvCorrelationId IS NULL
    THROW 51805, 'Move: @MvDocumentId, @MvTargetProjectCode, @MvUserId and @MvCorrelationId are required.', 1;
IF @MvMode = 'Apply' AND LEN(LTRIM(RTRIM(ISNULL(@MvReason, N'')))) < 10
    THROW 51806, 'Move: Apply needs a reason (at least 10 characters).', 1;
-- review M-5: the acting user must hold SystemAdministrator (the same role the purge e2e uses)
IF NOT EXISTS (SELECT 1 FROM sec.RoleAssignment ra JOIN sec.Role r ON r.Id = ra.RoleId
               WHERE ra.UserId = @MvUserId AND r.Code = N'SystemAdministrator' AND (ra.ValidTo IS NULL OR ra.ValidTo > SYSUTCDATETIME()))
    THROW 51817, 'Move: @MvUserId must hold the SystemAdministrator role.', 1;
IF @MvMode = 'Apply' AND @MvPreImage IS NULL THROW 51818, 'Move: Apply needs the pre-image (Export-PreImage first).', 1;

DECLARE @MvSrc int, @MvTgt int, @MvTpl int, @MvKey nvarchar(200), @MvSrcKind tinyint, @MvTgtKind tinyint,
        @MvSrcCode nvarchar(64), @MvTplWasNull bit, @MvRuns int = 0, @MvMsg nvarchar(2000),
        @MvQ17Conflicts int = 0, @MvQ17Copies int = 0, @MvQ17Locked int = 0, @MvQ17Inst int = 0, @MvQ17Rows int = 0,
        @MvRemoved int = 0, @MvCalcCopiesKept int = 0, @MvMismatch int = 0, @MvNonOwner int = 0, @MvOwnerBad int = 0,
        @MvCellsBefore int, @MvCellsAfter int, @MvSumBefore bigint, @MvSumAfter bigint, @MvNow datetime2(3);

SELECT @MvSrc = d.ProjectId, @MvKey = d.BusinessKey, @MvTplWasNull = CASE WHEN d.TemplateId IS NULL THEN 1 ELSE 0 END,
       @MvTpl = COALESCE(d.TemplateId, v.TemplateId), @MvSrcKind = p.PeriodKind, @MvSrcCode = p.Code
FROM doc.Document d
JOIN doc.Project p ON p.Id = d.ProjectId
JOIN cfg.TemplateVersion v ON v.Id = p.TemplateVersionId
WHERE d.Id = @MvDocumentId;
IF @MvSrc IS NULL THROW 51807, 'Move: document not found.', 1;

SELECT @MvTgt = p.Id, @MvTgtKind = p.PeriodKind FROM doc.Project p WHERE p.Code = @MvTargetProjectCode;
IF @MvTgt IS NULL THROW 51808, 'Move: target project not found.', 1;

CREATE TABLE #MvBlock (Code varchar(40) COLLATE DATABASE_DEFAULT NOT NULL, Detail nvarchar(4000) COLLATE DATABASE_DEFAULT NULL);
CREATE TABLE #MvBefore (TableDefId int NOT NULL, RowKey nvarchar(100) COLLATE DATABASE_DEFAULT NOT NULL, ColumnDefId int NOT NULL,
                        Yr int NOT NULL, Mon int NOT NULL, ValueString nvarchar(1000) COLLATE DATABASE_DEFAULT NULL, ValueNumeric decimal(34,16) NULL,
                        ValueDate datetime2(3) NULL, ValueBool bit NULL, ValueRegistryEntryId int NULL, ValueUnitId int NULL,
                        PRIMARY KEY (TableDefId, RowKey, ColumnDefId, Yr));
CREATE TABLE #MvCopy (PeriodKey int NOT NULL, TableRowId bigint NOT NULL, ColumnDefId int NOT NULL, RowKey nvarchar(100) COLLATE DATABASE_DEFAULT NOT NULL,
                      IsEmpty bit NOT NULL, IsCalculated bit NOT NULL, OwnerHas bit NOT NULL, SameValue bit NOT NULL, Disp nvarchar(1000) COLLATE DATABASE_DEFAULT NULL,
                      PRIMARY KEY (PeriodKey, TableRowId, ColumnDefId));

BEGIN TRAN;

-- locks: both project rows and the document row (re-read facts below run under them)
SELECT @MvMsg = NULL FROM doc.Project WITH (UPDLOCK, HOLDLOCK) WHERE Id IN (@MvSrc, @MvTgt);
SELECT @MvMsg = NULL FROM doc.Document WITH (UPDLOCK, HOLDLOCK) WHERE Id = @MvDocumentId;

-- review M-1: the product's own edit locks (SheetEditGate names): structure exclusive, then every sheet x copy x period
-- of the document's instances and of the target year (owner periods created by the relocation), ascending.
DECLARE @MvLock nvarchar(255), @MvRc int;
SET @MvLock = CONCAT(N'ecr:doc-structure:', @MvDocumentId);
EXEC @MvRc = sp_getapplock @Resource = @MvLock, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = @MvLockTimeout;
IF @MvRc < 0 THROW 51819, 'Move: the document structure is busy (sp_getapplock).', 1;
DECLARE lk CURSOR LOCAL FAST_FORWARD FOR
    SELECT CONCAT(N'ecr:sheet-edit:', @MvDocumentId, N':', x.SheetDefId, N':', x.PeriodKey, CASE WHEN x.CopyId IS NULL THEN N'' ELSE CONCAT(N':c', x.CopyId) END)
    FROM (SELECT td.SheetDefId, ti.SheetCopyId AS CopyId, ti.PeriodKey
          FROM doc.TableInstance ti JOIN cfg.TableDef td ON td.Id = ti.TableDefId WHERE ti.DocumentId = @MvDocumentId
          UNION
          SELECT td.SheetDefId, CAST(NULL AS bigint), p.PeriodKey
          FROM doc.TableInstance ti JOIN cfg.TableDef td ON td.Id = ti.TableDefId
          JOIN doc.Period p ON p.ProjectId = @MvTgt AND p.PeriodKey / 100 = ti.PeriodKey / 100
          WHERE ti.DocumentId = @MvDocumentId) x
    ORDER BY x.SheetDefId, ISNULL(x.CopyId, 0), x.PeriodKey;
OPEN lk; FETCH NEXT FROM lk INTO @MvLock;
WHILE @@FETCH_STATUS = 0
BEGIN
    EXEC @MvRc = sp_getapplock @Resource = @MvLock, @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = @MvLockTimeout;
    IF @MvRc < 0 BEGIN SET @MvMsg = CONCAT(N'Move: sheet lock busy: ', @MvLock); THROW 51819, @MvMsg, 1; END;
    FETCH NEXT FROM lk INTO @MvLock;
END;
CLOSE lk; DEALLOCATE lk;

-- review M-1: Apply moves exactly the state of the pre-image (cell checksum and run ids as exported)
IF @MvPreImage IS NOT NULL
BEGIN
    IF DB_ID(@MvPreImage) IS NULL OR @MvPreImage NOT LIKE N'EcrMovePre[_]%' OR @MvPreImage LIKE N'%[^A-Za-z0-9_-]%'
        THROW 51816, 'Move: pre-image database not found.', 1;
    DECLARE @MvPiCells int, @MvPiSum bigint, @MvPiRuns nvarchar(max), @MvPiSql nvarchar(max);
    SET @MvPiSql = N'SELECT @c = Cells, @s = CellChecksum, @r = RunIds FROM ' + QUOTENAME(@MvPreImage) + N'.dbo.Manifest WHERE DocumentId = @d;';
    EXEC sp_executesql @MvPiSql, N'@d bigint, @c int OUTPUT, @s bigint OUTPUT, @r nvarchar(max) OUTPUT',
         @d = @MvDocumentId, @c = @MvPiCells OUTPUT, @s = @MvPiSum OUTPUT, @r = @MvPiRuns OUTPUT;
    IF @MvPiCells IS NULL THROW 51816, 'Move: the document is not in the pre-image.', 1;
    IF @MvPiCells <> (SELECT COUNT(*) FROM doc.CellValue cv JOIN doc.TableRow r ON r.PeriodKey = cv.PeriodKey AND r.Id = cv.TableRowId
                      JOIN doc.TableInstance i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId WHERE i.DocumentId = @MvDocumentId)
       OR @MvPiSum <> (SELECT ISNULL(SUM(CAST(CHECKSUM(cv.PeriodKey, cv.TableRowId, cv.ColumnDefId, cv.ValueString, cv.ValueNumeric, cv.ValueDate,
                              cv.ValueBool, cv.ValueRegistryEntryId, cv.ValueUnitId, cv.IsCalculated, cv.IsEmpty) AS bigint)), 0)
                       FROM doc.CellValue cv JOIN doc.TableRow r ON r.PeriodKey = cv.PeriodKey AND r.Id = cv.TableRowId
                       JOIN doc.TableInstance i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId WHERE i.DocumentId = @MvDocumentId)
       OR ISNULL(@MvPiRuns, N'') <> ISNULL((SELECT STRING_AGG(CAST(Id AS nvarchar(max)), N',') WITHIN GROUP (ORDER BY Id)
                                            FROM calc.CalculationRun WHERE DocumentId = @MvDocumentId), N'')
        THROW 51816, 'Move: the document changed since the pre-image (cells or runs) - export a new pre-image.', 1;

    -- AC-28: everything Reverse puts back must equal the pre-image NOW, by content (the checksum above covers cells only:
    -- rows, styles, formula overrides and reopens changed between PreImage and Apply would be reverted silently)
    DECLARE @MvPi TABLE (Ord int IDENTITY, Src nvarchar(128), Pre nvarchar(128), Cols nvarchar(max), Doc nvarchar(max));
    DECLARE @MvPiByInst nvarchar(400) = N'EXISTS (SELECT 1 FROM <TableInstance> i WHERE i.PeriodKey = s.PeriodKey AND i.Id = s.TableInstanceId AND i.DocumentId = @d)',
            @MvPiByRow nvarchar(400) = N'EXISTS (SELECT 1 FROM <TableRow> r JOIN <TableInstance> i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId WHERE r.PeriodKey = s.PeriodKey AND r.Id = s.TableRowId AND i.DocumentId = @d)';
    INSERT @MvPi (Src, Pre, Cols, Doc) VALUES
        (N'doc.TableInstance', N'doc_TableInstance', N's.PeriodKey, s.Id, s.TableDefId, s.SheetCopyId', N's.DocumentId = @d'),
        (N'doc.TableRow', N'doc_TableRow', N's.PeriodKey, s.Id, s.TableInstanceId, s.RowKey, s.RowDefId, s.Ordinal, s.IsDeleted, s.IsOrphaned, s.OrphanedAt', @MvPiByInst),
        (N'doc.CellValue', N'doc_CellValue', N's.PeriodKey, s.TableRowId, s.ColumnDefId, s.TableDefId, s.ValueString, s.ValueNumeric, s.ValueDate, s.ValueBool, s.ValueRegistryEntryId, s.ValueUnitId, s.IsCalculated, s.IsEmpty', @MvPiByRow),
        (N'doc.CellStyle', N'doc_CellStyle', N's.PeriodKey, s.TableRowId, s.ColumnDefId, s.BackgroundHex, s.ForegroundHex, s.IsBold', @MvPiByRow),
        (N'doc.CellFormulaOverride', N'doc_CellFormulaOverride', N's.PeriodKey, s.TableRowId, s.ColumnDefId, s.TableInstanceId, s.Reason, s.SetByUserId, s.SetAt', @MvPiByInst),
        (N'doc.DocumentPeriodReopen', N'doc_DocumentPeriodReopen', N's.Id, s.PeriodKey, s.OpenUntil, s.Reason, s.OpenedByUserId, s.OpenedAt, s.ClosedAt', N's.DocumentId = @d');
    DECLARE @MvPiOrd int = 1, @MvPiMax int = (SELECT MAX(Ord) FROM @MvPi), @MvPiName nvarchar(128), @MvPiDiff int,
            @MvPiP nvarchar(300) = QUOTENAME(@MvPreImage) + N'.dbo.', @MvPiLive nvarchar(max), @MvPiPre nvarchar(max);
    WHILE @MvPiOrd <= @MvPiMax
    BEGIN
        SELECT @MvPiName = Src,
               @MvPiLive = N'SELECT ' + Cols + N' FROM ' + Src + N' s WHERE ' + REPLACE(REPLACE(Doc, N'<', N'doc.'), N'>', N''),
               @MvPiPre = N'SELECT ' + Cols + N' FROM ' + @MvPiP + Pre + N' s WHERE ' + REPLACE(REPLACE(Doc, N'<', @MvPiP + N'doc_'), N'>', N'')
        FROM @MvPi WHERE Ord = @MvPiOrd;
        SET @MvPiSql = N'SELECT @n = (SELECT COUNT(*) FROM (' + @MvPiLive + N' EXCEPT ' + @MvPiPre + N') a) + (SELECT COUNT(*) FROM (' + @MvPiPre + N' EXCEPT ' + @MvPiLive + N') b);';
        EXEC sp_executesql @MvPiSql, N'@d bigint, @n int OUTPUT', @d = @MvDocumentId, @n = @MvPiDiff OUTPUT;
        IF @MvPiDiff > 0
        BEGIN
            SET @MvMsg = CONCAT(N'Move: the document changed since the pre-image (', @MvPiName, N': ', @MvPiDiff, N' row(s)) - export a new pre-image.');
            THROW 51816, @MvMsg, 1;
        END;
        SET @MvPiOrd += 1;
    END;
END;

-------------------------------------------------------------------------------------------------
-- blockers
-------------------------------------------------------------------------------------------------
IF @MvSrc = @MvTgt INSERT #MvBlock VALUES ('sameProject', @MvTargetProjectCode);

-- AC-11 (v2 C9): ANY queued/running job refuses (worker drained, then stopped); the list names them - never killed here
INSERT #MvBlock (Code, Detail)
SELECT 'jobsRunning', CONCAT(COUNT(*), N' queued/running job(s): ',
       STRING_AGG(CAST(CONCAT(JobId, N' [', State, N', heartbeat ', CONVERT(nvarchar(23), HeartbeatAt, 126), N']') AS nvarchar(max)), N'; '))
FROM itg.JobProgress WHERE State IN (N'Queued', N'Running') HAVING COUNT(*) > 0;

-- AC-10 (v2 C8, T3-1): delayed enqueues (D582 itg.PendingDelayedJob) fire after the worker restarts - refuse while any exist
IF OBJECT_ID(N'itg.PendingDelayedJob', N'U') IS NOT NULL
BEGIN
    DECLARE @MvDelayed int, @MvDelayedIds nvarchar(max);
    EXEC sp_executesql N'SELECT @n = COUNT(*), @ids = STRING_AGG(CAST(JobId AS nvarchar(max)), N''; '') FROM itg.PendingDelayedJob;',
         N'@n int OUTPUT, @ids nvarchar(max) OUTPUT', @n = @MvDelayed OUTPUT, @ids = @MvDelayedIds OUTPUT;
    IF @MvDelayed > 0 INSERT #MvBlock VALUES ('pendingDelayed', CONCAT(@MvDelayed, N' delayed job(s): ', LEFT(@MvDelayedIds, 3500)));
END;

-- AC-10/AC-17 (T3-3): every column that ties a row to THIS document (DocumentId, TableInstanceId, TableRowId,
-- CalculationRunId) or to the SOURCE project (ProjectId) is scanned. A table outside the reviewed lists below that holds such
-- rows refuses ('unknownReference') - new schema of the window batch must be reviewed before the move, not silently left
-- behind. Reviewed document-bound tables follow the document unchanged (they are keyed by document/instance/row/run Ids).
DECLARE @MvKnownDoc TABLE (Name sysname COLLATE DATABASE_DEFAULT PRIMARY KEY);
INSERT @MvKnownDoc VALUES
 (N'arc.AuditCellChange'),(N'arc.CalculationResult'),(N'arc.CalculationStep'),(N'arc.CellChange'),(N'arc.CellPermitPart'),
 (N'arc.TableInstance'),(N'arc.CellFormulaOverride'),(N'arc.TableRow'),(N'arc.CellStyle'),(N'arc.CellValue'),(N'arc.CalcSnapshotRun'),
 (N'aud.CellChange'),(N'aud.RowChange'),
 (N'calc.CalculationInput'),(N'calc.CalculationIssue'),(N'calc.CalculationResult'),(N'calc.CalculationRun'),(N'calc.CalculationStep'),
 (N'calc.CalculationRowStatus'),(N'calc.FormulaError'),(N'calc.SubmissionSnapshot'),
 (N'doc.CellPermitPart'),(N'doc.DocumentHeaderValue'),(N'doc.DocumentIndexValue'),(N'doc.DocumentPeriodReopen'),(N'doc.DocumentSheet'),(N'doc.OwnerStandInDocument'),
 (N'doc.EditAssignment'),(N'doc.PermitSegment'),(N'doc.RowLock'),(N'doc.TableDiscussion'),(N'doc.TableDiscussionMention'),
 (N'doc.TableDiscussionMessage'),(N'doc.TableDiscussionRead'),(N'doc.TableInstance'),(N'doc.TableRow'),(N'doc.CellValue'),
 (N'doc.CellStyle'),(N'doc.CellFormulaOverride'),(N'doc.SheetPeriodWaiver'),
 (N'ext.SourceEventMap'),(N'ext.RowWindowValue'),(N'ext.SourceEventLink'),(N'ext.CellSourceValue'),(N'ext.WaitingCellValue'),
 (N'itg.JobProgress'),(N'itg.JobRunHistory'),(N'itg.DocumentRecalcMark'),
 (N'wf.ApprovalEvent'),(N'wf.ApprovalState'),(N'wf.ApprovedHiddenRow'),(N'wf.ValidationResult');
-- project-bound: not moved (calendar, bindings, route, grants of the source stay with it and go with the purge)
DECLARE @MvKnownPrj TABLE (Name sysname COLLATE DATABASE_DEFAULT PRIMARY KEY);
INSERT @MvKnownPrj VALUES
 (N'arc.CalcSnapshotRun'),(N'calc.CalcSubject'),(N'calc.CalcSubjectProject'),(N'calc.CalcSubjectProjectFilter'),(N'calc.CalcSubjectSourceProject'),(N'calc.CalculationRun'),(N'calc.RecalculationApproval'),(N'cfg.ColumnRenameProject'),(N'doc.Document'),(N'doc.OwnerStandIn'),(N'doc.Period'),(N'doc.Project'),(N'doc.ProjectRollover'),
 (N'doc.ProjectTemplate'),(N'doc.ProjectTemplateVersion'),(N'doc.ProjectWindowChange'),(N'itg.ArchiveRun'),(N'itg.ArchiveTransferRequest'),(N'rpt.ViewProjectScope'),(N'sys_ecr.ArchiveNotice'),(N'sys_ecr.ProjectRolloverRecipient'),(N'wf.ApprovalRoute');

DECLARE @MvScanTbl sysname, @MvScanCol sysname, @MvScanSql nvarchar(max), @MvScanN int;
DECLARE scan CURSOR LOCAL FAST_FORWARD FOR
    SELECT s.name + N'.' + t.name, c.name
    FROM sys.columns c JOIN sys.tables t ON t.object_id = c.object_id JOIN sys.schemas s ON s.schema_id = t.schema_id
    WHERE t.is_ms_shipped = 0 AND t.temporal_type <> 1
      AND ((c.name IN (N'DocumentId', N'TableInstanceId', N'TableRowId', N'CalculationRunId')
            AND s.name + N'.' + t.name NOT IN (SELECT Name FROM @MvKnownDoc))
        OR (c.name = N'ProjectId' AND s.name + N'.' + t.name NOT IN (SELECT Name FROM @MvKnownPrj)))
    ORDER BY 1, 2;
OPEN scan; FETCH NEXT FROM scan INTO @MvScanTbl, @MvScanCol;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @MvScanSql = N'SELECT @n = COUNT(*) FROM ' + QUOTENAME(PARSENAME(@MvScanTbl, 2)) + N'.' + QUOTENAME(PARSENAME(@MvScanTbl, 1))
        + N' x WHERE x.' + QUOTENAME(@MvScanCol) + CASE @MvScanCol
            WHEN N'DocumentId'       THEN N' = @d'
            WHEN N'ProjectId'        THEN N' = @p'
            WHEN N'TableInstanceId'  THEN N' IN (SELECT Id FROM doc.TableInstance WHERE DocumentId = @d)'
            WHEN N'TableRowId'       THEN N' IN (SELECT r.Id FROM doc.TableRow r JOIN doc.TableInstance i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId WHERE i.DocumentId = @d)'
            ELSE                          N' IN (SELECT Id FROM calc.CalculationRun WHERE DocumentId = @d)' END + N';';
    EXEC sp_executesql @MvScanSql, N'@d bigint, @p int, @n int OUTPUT', @d = @MvDocumentId, @p = @MvSrc, @n = @MvScanN OUTPUT;
    IF @MvScanN > 0 INSERT #MvBlock VALUES ('unknownReference', CONCAT(@MvScanTbl, N'.', @MvScanCol, N': ', @MvScanN, N' row(s) not reviewed for the move'));
    FETCH NEXT FROM scan INTO @MvScanTbl, @MvScanCol;
END;
CLOSE scan; DEALLOCATE scan;

-- AC-17: the Q-17 relocation (monthly target, MonthsInColumns) writes owner copies of CELLS only; rows bound to the source
-- instance/row ids that it does not carry (formula overrides, formula errors, row windows, source event links) would stay on
-- the January instance - refuse instead of leaving them behind.
IF @MvTgtKind = 0
BEGIN
    INSERT #MvBlock (Code, Detail)
    SELECT 'instanceBound', CONCAT(x.Name, N': ', x.N, N' row(s) on a relocated instance')
    FROM (SELECT N'doc.CellFormulaOverride' AS Name, COUNT(*) AS N FROM doc.CellFormulaOverride o JOIN doc.TableInstance i ON i.Id = o.TableInstanceId
            JOIN cfg.TableDef td ON td.Id = i.TableDefId AND td.LayoutKind = 0 WHERE i.DocumentId = @MvDocumentId
          UNION ALL
          SELECT N'calc.FormulaError', COUNT(*) FROM calc.FormulaError e JOIN doc.TableInstance i ON i.Id = e.TableInstanceId
            JOIN cfg.TableDef td ON td.Id = i.TableDefId AND td.LayoutKind = 0 WHERE i.DocumentId = @MvDocumentId
          UNION ALL
          SELECT N'ext.RowWindowValue', COUNT(*) FROM ext.RowWindowValue w JOIN doc.TableInstance i ON i.Id = w.TableInstanceId
            JOIN cfg.TableDef td ON td.Id = i.TableDefId AND td.LayoutKind = 0 WHERE i.DocumentId = @MvDocumentId
          UNION ALL
          SELECT N'ext.SourceEventLink', COUNT(*) FROM ext.SourceEventLink l JOIN doc.TableInstance i ON i.Id = l.TableInstanceId
            JOIN cfg.TableDef td ON td.Id = i.TableDefId AND td.LayoutKind = 0 WHERE i.DocumentId = @MvDocumentId
          -- AC-43: what a user put on a month cell that does not live in its owner period yet - the relocation carries values only
          UNION ALL
          SELECT N'doc.CellStyle', COUNT(*) FROM doc.CellStyle s JOIN doc.TableRow r ON r.PeriodKey = s.PeriodKey AND r.Id = s.TableRowId
            JOIN doc.TableInstance i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId JOIN cfg.TableDef td ON td.Id = i.TableDefId AND td.LayoutKind = 0
            JOIN cfg.ColumnDef col ON col.Id = s.ColumnDefId AND col.IsMonthColumn = 1 AND col.MonthNumber <> s.PeriodKey % 100 WHERE i.DocumentId = @MvDocumentId
          UNION ALL
          SELECT N'doc.CellPermitPart', COUNT(*) FROM doc.CellPermitPart s JOIN cfg.TableDef td ON td.Id = s.TableDefId AND td.LayoutKind = 0
            JOIN cfg.ColumnDef col ON col.Id = s.ColumnDefId AND col.IsMonthColumn = 1 AND col.MonthNumber <> s.PeriodKey % 100 WHERE s.DocumentId = @MvDocumentId
          -- a row lock and a table discussion cover the whole table of their period, i.e. the month columns that move away
          UNION ALL
          SELECT N'doc.RowLock', COUNT(*) FROM doc.RowLock s WHERE s.DocumentId = @MvDocumentId AND s.ReleasedAt IS NULL AND s.LockUntil > SYSUTCDATETIME()
            AND EXISTS (SELECT 1 FROM doc.TableInstance i JOIN cfg.TableDef td ON td.Id = i.TableDefId AND td.LayoutKind = 0 JOIN cfg.SheetDef sd ON sd.Id = td.SheetDefId
                        WHERE i.DocumentId = s.DocumentId AND i.PeriodKey = s.PeriodKey AND td.Code = s.TableCode AND sd.Code = s.SheetCode)
          UNION ALL
          SELECT N'doc.TableDiscussionMessage', COUNT(*) FROM doc.TableDiscussionMessage s WHERE s.DocumentId = @MvDocumentId AND s.DeletedAt IS NULL
            AND EXISTS (SELECT 1 FROM doc.TableInstance i JOIN cfg.TableDef td ON td.Id = i.TableDefId AND td.LayoutKind = 0
                        WHERE i.DocumentId = s.DocumentId AND i.PeriodKey = s.PeriodKey AND td.Code = s.TableDefCode)) x
    WHERE x.N > 0;
END;

-- Values of a source that wait to be written (ext.WaitingCellValue, mostly for an approved month) go with the document: they are keyed by
-- the instance, the row and the column, which keep their ids. Held from here to the end of the transaction; not one may change on the way.
DECLARE @MvWaitBefore int, @MvWaitSumBefore bigint, @MvWaitAfter int, @MvWaitSumAfter bigint;
SELECT @MvWaitBefore = COUNT(*), @MvWaitSumBefore = ISNULL(SUM(CAST(CHECKSUM(PeriodKey, TableInstanceId, RowKey, ColumnDefId, Origin, CAST(RowVersion AS binary(8))) AS bigint)), 0)
FROM ext.WaitingCellValue WITH (UPDLOCK, HOLDLOCK) WHERE DocumentId = @MvDocumentId;

-- One has no place after the move: the relocation (as for AC-43 above) carries the CELLS of a month column to the period of its month and
-- leaves the waiting value behind. Refuse and tell the person which values, what holds them and what to do, in the language of
-- @MvUserId. The message of THROW is short, so both lists are cut and say so; the document shows all of them.
DECLARE @MvWait TABLE (Id int IDENTITY PRIMARY KEY, PeriodKey int NOT NULL, TableDefId int NOT NULL, SheetDefId int NULL, CopyId bigint NOT NULL,
                       RowKey nvarchar(100) COLLATE DATABASE_DEFAULT NOT NULL, ColumnDefId int NOT NULL, Val nvarchar(60) COLLATE DATABASE_DEFAULT NULL,
                       BlockersJson nvarchar(max) COLLATE DATABASE_DEFAULT NOT NULL);
INSERT @MvWait (PeriodKey, TableDefId, SheetDefId, CopyId, RowKey, ColumnDefId, Val, BlockersJson)
SELECT w.PeriodKey, w.TableDefId, td.SheetDefId, ISNULL(i.SheetCopyId, 0), w.RowKey, w.ColumnDefId,
       CASE WHEN LEN(w.Value) > 60 THEN LEFT(w.Value, 57) + N'...' ELSE w.Value END, w.BlockersJson
FROM ext.WaitingCellValue w
LEFT JOIN doc.TableInstance i ON i.PeriodKey = w.PeriodKey AND i.Id = w.TableInstanceId
LEFT JOIN cfg.TableDef td ON td.Id = w.TableDefId
LEFT JOIN cfg.SheetDef sd ON sd.Id = td.SheetDefId
LEFT JOIN cfg.ColumnDef col ON col.Id = w.ColumnDefId
WHERE w.DocumentId = @MvDocumentId AND @MvTgtKind = 0 AND td.LayoutKind = 0 AND col.IsMonthColumn = 1 AND col.MonthNumber <> w.PeriodKey % 100
ORDER BY sd.Ordinal, ISNULL(i.SheetCopyId, 0), td.Ordinal, w.PeriodKey, w.RowKey, col.Ordinal, w.Origin;
DECLARE @MvWaitN int = @@ROWCOUNT;
IF @MvWaitN > 0
BEGIN
    DECLARE @MvLang nvarchar(10) = COALESCE(
        (SELECT REPLACE(ValueJson, N'"', N'') FROM sec.UserPreference WHERE UserId = @MvUserId AND [Key] = 'language'),
        (SELECT TOP (1) Code FROM sys_ecr.Language WHERE IsDefault = 1), N'en');

    -- the English literals serve a database without the keys; they equal the seed (DocumentMoveSqlTests)
    DECLARE @MvText TABLE (Name varchar(60) COLLATE DATABASE_DEFAULT PRIMARY KEY, Val nvarchar(1000) COLLATE DATABASE_DEFAULT NOT NULL);
    INSERT @MvText (Name, Val)
    SELECT k.Name, COALESCE(u.Value, k.En)
    FROM (VALUES
        ('documentMove.waiting.refused', N'The document was not moved: values of a source wait to be written ({count}). This move cannot take them along, and left behind they would be lost.'),
        ('documentMove.waiting.relocated', N'The target project is monthly, so these columns move to the period of their own month, and a waiting value has no place there yet.'),
        ('documentMove.waiting.reopen', N'An approved period never changes by itself. Reopen for edits: {months}. A closed period has to be opened first. When the values are written, approve again, then run PreImage and the move once more.'),
        ('documentMove.waiting.collect', N'Not held back by an approved period: {count}. Collect the source again and look at Issues of the document, then run PreImage and the move once more.'),
        ('documentMove.waiting.cells', N'Where they wait (all of them are in Issues of the document): {cells}'),
        ('documentMove.waiting.cell', N'{sheet}, {table}, row {row}, column {column}, {month}: {value}'),
        ('issues.waiting.empty', N'empty'),
        ('issues.waiting.first', N'The first {shown} of {count}')) k (Name, En)
    OUTER APPLY (SELECT TOP (1) s.Value FROM sys_ecr.UiString s WHERE s.[Key] = k.Name AND s.LanguageCode IN (@MvLang, N'en')
                 ORDER BY CASE WHEN s.LanguageCode = @MvLang THEN 0 ELSE 1 END) u;
    DECLARE @MvCellText nvarchar(1000) = (SELECT Val FROM @MvText WHERE Name = 'documentMove.waiting.cell'),
            @MvEmptyText nvarchar(1000) = (SELECT Val FROM @MvText WHERE Name = 'issues.waiting.empty'),
            @MvFirstText nvarchar(1000) = (SELECT Val FROM @MvText WHERE Name = 'issues.waiting.first');

    -- the approved months that hold them back
    DECLARE @MvHeld TABLE (WaitId int NOT NULL, SheetDefId int NOT NULL, CopyId bigint NOT NULL, PeriodKey int NOT NULL);
    INSERT @MvHeld (WaitId, SheetDefId, CopyId, PeriodKey)
    SELECT w.Id, b.s, ISNULL(b.c, 0), a.PeriodKey
    FROM @MvWait w
    CROSS APPLY OPENJSON(w.BlockersJson) WITH (s int '$.sheetDefId', c bigint '$.copyId', periods nvarchar(max) '$.periods' AS JSON) b
    CROSS APPLY OPENJSON(b.periods) q
    JOIN wf.ApprovalState a ON a.DocumentId = @MvDocumentId AND a.SheetDefId = b.s AND a.PeriodKey = CAST(q.value AS int)
                           AND ISNULL(a.SheetCopyId, 0) = ISNULL(b.c, 0) AND a.Status = 2;   -- ApprovalStatus.Approved = 2
    DECLARE @MvFree int = (SELECT COUNT(*) FROM @MvWait w WHERE NOT EXISTS (SELECT 1 FROM @MvHeld h WHERE h.WaitId = w.Id));

    -- a sheet as its tab shows it (SheetCopyNaming): the name of the document first, with a number where the sheet has copies
    DECLARE @MvSheet TABLE (SheetDefId int NOT NULL, CopyId bigint NOT NULL, Ordinal int NOT NULL, Label nvarchar(80) COLLATE DATABASE_DEFAULT NOT NULL,
                            PRIMARY KEY (SheetDefId, CopyId));
    INSERT @MvSheet (SheetDefId, CopyId, Ordinal, Label)
    SELECT k.SheetDefId, k.CopyId, sd.Ordinal,
           CONCAT(CASE WHEN LEN(n.v) > 60 THEN LEFT(n.v, 57) + N'...' ELSE n.v END,
                  CASE WHEN c.CopyOrdinal IS NOT NULL THEN CONCAT(N' ', c.CopyOrdinal)
                       WHEN EXISTS (SELECT 1 FROM doc.DocumentSheet x WHERE x.DocumentId = @MvDocumentId AND x.SheetDefId = k.SheetDefId AND x.CopyOfId IS NOT NULL) THEN N' 1' END)
    FROM (SELECT SheetDefId, CopyId FROM @MvHeld UNION SELECT SheetDefId, CopyId FROM @MvWait WHERE SheetDefId IS NOT NULL) k
    JOIN cfg.SheetDef sd ON sd.Id = k.SheetDefId
    LEFT JOIN doc.DocumentSheet c ON c.Id = k.CopyId
    LEFT JOIN doc.DocumentSheet o ON o.DocumentId = @MvDocumentId AND o.SheetDefId = k.SheetDefId AND o.CopyOfId IS NULL
    CROSS APPLY (SELECT v = COALESCE((SELECT TOP (1) j.value COLLATE DATABASE_DEFAULT
                                      FROM (VALUES (0, o.NameOverrideL10n), (1, sd.NameL10n)) x (Src, Names) CROSS APPLY OPENJSON(x.Names) j
                                      WHERE j.[key] IN (@MvLang, N'en') AND j.value <> N''
                                      ORDER BY CASE WHEN j.[key] = @MvLang THEN 0 ELSE 1 END, x.Src), sd.Code)) n;

    DECLARE @MvPart TABLE (Kind tinyint NOT NULL, Ord int NOT NULL, Txt nvarchar(max) COLLATE DATABASE_DEFAULT NOT NULL, PRIMARY KEY (Kind, Ord));
    INSERT @MvPart (Kind, Ord, Txt)
    SELECT 1, ROW_NUMBER() OVER (ORDER BY s.Ordinal, s.SheetDefId, s.CopyId), CONCAT(s.Label, N' ', m.Months)
    FROM @MvSheet s
    CROSS APPLY (SELECT Months = STRING_AGG(CONCAT(h.PeriodKey / 100, N'-', RIGHT(CONCAT(N'0', h.PeriodKey % 100), 2)), N', ') WITHIN GROUP (ORDER BY h.PeriodKey)
                 FROM (SELECT DISTINCT x.PeriodKey FROM @MvHeld x WHERE x.SheetDefId = s.SheetDefId AND x.CopyId = s.CopyId) h) m
    WHERE m.Months IS NOT NULL;
    INSERT @MvPart (Kind, Ord, Txt)
    SELECT TOP (20) 2, w.Id,
           REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(REPLACE(@MvCellText, N'{month}', CONCAT(w.PeriodKey / 100, N'-', RIGHT(CONCAT(N'0', w.PeriodKey % 100), 2))),
               N'{sheet}', ISNULL(s.Label, N'?')),
               N'{table}', CASE WHEN LEN(tn.v) > 60 THEN LEFT(tn.v, 57) + N'...' ELSE tn.v END),
               N'{row}', CASE WHEN LEN(rn.v) > 60 THEN LEFT(rn.v, 57) + N'...' ELSE rn.v END),
               N'{column}', CASE WHEN LEN(cn.v) > 60 THEN LEFT(cn.v, 57) + N'...' ELSE cn.v END),
               N'{value}', ISNULL(w.Val, @MvEmptyText))
    FROM @MvWait w
    LEFT JOIN @MvSheet s ON s.SheetDefId = w.SheetDefId AND s.CopyId = w.CopyId
    LEFT JOIN cfg.TableDef td ON td.Id = w.TableDefId
    LEFT JOIN cfg.ColumnDef col ON col.Id = w.ColumnDefId
    CROSS APPLY (SELECT v = COALESCE((SELECT TOP (1) j.value COLLATE DATABASE_DEFAULT FROM OPENJSON(td.NameL10n) j WHERE j.[key] IN (@MvLang, N'en') AND j.value <> N''
                                      ORDER BY CASE WHEN j.[key] = @MvLang THEN 0 ELSE 1 END), td.Code, N'?')) tn
    CROSS APPLY (SELECT v = COALESCE((SELECT TOP (1) j.value COLLATE DATABASE_DEFAULT FROM OPENJSON(col.HeaderL10n) j WHERE j.[key] IN (@MvLang, N'en') AND j.value <> N''
                                      ORDER BY CASE WHEN j.[key] = @MvLang THEN 0 ELSE 1 END), col.Code, N'?')) cn
    CROSS APPLY (SELECT v = COALESCE((SELECT TOP (1) j.value COLLATE DATABASE_DEFAULT FROM cfg.RowDef rd CROSS APPLY OPENJSON(rd.LabelL10n) j
                                      WHERE rd.TableDefId = w.TableDefId AND rd.RowKey = w.RowKey AND rd.IsDeleted = 0 AND j.[key] IN (@MvLang, N'en') AND j.value <> N''
                                      ORDER BY CASE WHEN j.[key] = @MvLang THEN 0 ELSE 1 END), w.RowKey)) rn
    ORDER BY w.Id;

    DECLARE @MvList TABLE (Kind tinyint NOT NULL PRIMARY KEY, Txt nvarchar(max) COLLATE DATABASE_DEFAULT NOT NULL);
    INSERT @MvList (Kind, Txt)
    SELECT p.Kind, CONCAT(STRING_AGG(p.Txt, N'; ') WITHIN GROUP (ORDER BY p.Ord),
                          CASE WHEN COUNT(*) < MAX(p.Total)
                               THEN CONCAT(N' (', REPLACE(REPLACE(@MvFirstText, N'{shown}', CAST(COUNT(*) AS nvarchar(10))), N'{count}', CAST(MAX(p.Total) AS nvarchar(10))), N')') END)
    FROM (SELECT Kind, Ord, Txt, Total = CASE Kind WHEN 1 THEN COUNT(*) OVER (PARTITION BY Kind) ELSE @MvWaitN END,
                 Upto = SUM(LEN(Txt) + 2) OVER (PARTITION BY Kind ORDER BY Ord ROWS UNBOUNDED PRECEDING) FROM @MvPart) p
    WHERE p.Upto <= 500 OR p.Ord = 1
    GROUP BY p.Kind;

    INSERT #MvBlock (Code, Detail)
    SELECT 'waitingValues', LEFT(CONCAT(
        (SELECT REPLACE(Val, N'{count}', CAST(@MvWaitN AS nvarchar(10))) FROM @MvText WHERE Name = 'documentMove.waiting.refused'),
        (SELECT N' ' + Val FROM @MvText WHERE Name = 'documentMove.waiting.relocated'),
        (SELECT N' ' + REPLACE(t.Val, N'{months}', l.Txt) FROM @MvText t JOIN @MvList l ON l.Kind = 1 WHERE t.Name = 'documentMove.waiting.reopen'),
        (SELECT N' ' + REPLACE(Val, N'{count}', CAST(@MvFree AS nvarchar(10))) FROM @MvText WHERE Name = 'documentMove.waiting.collect' AND @MvFree > 0),
        (SELECT N' ' + REPLACE(t.Val, N'{cells}', l.Txt) FROM @MvText t JOIN @MvList l ON l.Kind = 2 WHERE t.Name = 'documentMove.waiting.cells')), 4000);
END;

INSERT #MvBlock (Code, Detail)
SELECT 'archived', CONCAT(N'project ', p.Code, N' status ', p.Status, N' archiving ', p.IsArchiving)
FROM doc.Project p WHERE p.Id IN (@MvSrc, @MvTgt) AND (p.Status = 4 OR p.IsArchiving = 1);   -- ProjectStatus.Archived = 4 (review M-3)
IF EXISTS (SELECT 1 FROM arc.TableInstance WHERE DocumentId = @MvDocumentId)
    INSERT #MvBlock VALUES ('archived', N'document has archived instances (arc.TableInstance)');
-- B69: any other archive row of the document (arc.* with DocumentId) refuses too - the archive is immutable
DECLARE @MvArcTbl sysname, @MvArcN int, @MvArcSql nvarchar(max);
DECLARE arcs CURSOR LOCAL FAST_FORWARD FOR
    SELECT t.name FROM sys.columns c JOIN sys.tables t ON t.object_id = c.object_id
    WHERE t.schema_id = SCHEMA_ID(N'arc') AND c.name = N'DocumentId' AND t.name <> N'TableInstance' AND t.temporal_type <> 1;
OPEN arcs; FETCH NEXT FROM arcs INTO @MvArcTbl;
WHILE @@FETCH_STATUS = 0
BEGIN
    SET @MvArcSql = N'SELECT @n = COUNT(*) FROM arc.' + QUOTENAME(@MvArcTbl) + N' WHERE DocumentId = @d;';
    EXEC sp_executesql @MvArcSql, N'@d bigint, @n int OUTPUT', @d = @MvDocumentId, @n = @MvArcN OUTPUT;
    IF @MvArcN > 0 INSERT #MvBlock VALUES ('archived', CONCAT(N'document has ', @MvArcN, N' row(s) in arc.', @MvArcTbl));
    FETCH NEXT FROM arcs INTO @MvArcTbl;
END;
CLOSE arcs; DEALLOCATE arcs;

INSERT #MvBlock (Code, Detail)
SELECT 'otherYear', CONCAT(N'instance year ', x.Yr, N' outside target ', YEAR(p.PeriodStart), N'..', YEAR(p.PeriodEnd))
FROM (SELECT DISTINCT PeriodKey / 100 AS Yr FROM doc.TableInstance WHERE DocumentId = @MvDocumentId) x
CROSS JOIN doc.Project p
WHERE p.Id = @MvTgt AND x.Yr NOT BETWEEN YEAR(p.PeriodStart) AND YEAR(p.PeriodEnd);

IF NOT EXISTS (SELECT 1 FROM doc.ProjectTemplate pt WHERE pt.ProjectId = @MvTgt AND pt.TemplateId = @MvTpl)
   AND NOT EXISTS (SELECT 1 FROM doc.Project p JOIN cfg.TemplateVersion v ON v.Id = p.TemplateVersionId
                   WHERE p.Id = @MvTgt AND v.TemplateId = @MvTpl)
    INSERT #MvBlock VALUES ('templateNotInTarget', CONCAT(N'template ', @MvTpl));

INSERT #MvBlock (Code, Detail)
SELECT 'versionMismatch', CONCAT(N'period ', k.PeriodKey, N': source v', doc.fn_TemplateVersionOf(@MvSrc, @MvTpl, k.PeriodKey),
                                 N' target v', ISNULL(CONVERT(nvarchar(20), doc.fn_TemplateVersionOf(@MvTgt, @MvTpl, k.PeriodKey)), N'none'))
FROM (SELECT DISTINCT PeriodKey FROM doc.TableInstance WHERE DocumentId = @MvDocumentId
      UNION   -- review M-4: also the owner periods the relocation creates
      SELECT DISTINCT (ti.PeriodKey / 100) * 100 + col.MonthNumber
      FROM doc.TableInstance ti
      JOIN cfg.TableDef td ON td.Id = ti.TableDefId AND td.LayoutKind = 0
      JOIN doc.TableRow r ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id AND r.IsDeleted = 0
      JOIN doc.CellValue cv ON cv.PeriodKey = r.PeriodKey AND cv.TableRowId = r.Id AND cv.IsEmpty = 0
      JOIN cfg.ColumnDef col ON col.Id = cv.ColumnDefId AND col.IsMonthColumn = 1 AND col.MonthNumber BETWEEN 1 AND 12
      WHERE ti.DocumentId = @MvDocumentId AND @MvTgtKind = 0) k
WHERE ISNULL(doc.fn_TemplateVersionOf(@MvTgt, @MvTpl, k.PeriodKey), -1) <> ISNULL(doc.fn_TemplateVersionOf(@MvSrc, @MvTpl, k.PeriodKey), -2);

-- T3-4 (P-1129-ACCESS-QZ): once owner-access 3b adds cfg.Template.MaxDocumentsPerProject, the template limit decides
-- (documents of the template in the target + this one > limit -> refuse); before that the boolean below does.
DECLARE @MvLimit int = NULL, @MvHasLimitCol bit = CASE WHEN COL_LENGTH(N'cfg.Template', N'MaxDocumentsPerProject') IS NULL THEN 0 ELSE 1 END;
IF @MvHasLimitCol = 1
BEGIN
    EXEC sp_executesql N'SELECT @l = MaxDocumentsPerProject FROM cfg.Template WHERE Id = @t;', N'@t int, @l int OUTPUT', @t = @MvTpl, @l = @MvLimit OUTPUT;
    INSERT #MvBlock (Code, Detail)
    SELECT 'documentLimit', CONCAT(N'target holds ', COUNT(*), N' document(s) of template ', @MvTpl, N', limit ', @MvLimit)
    FROM doc.Document d JOIN doc.Project p ON p.Id = d.ProjectId JOIN cfg.TemplateVersion v ON v.Id = p.TemplateVersionId
    WHERE @MvLimit IS NOT NULL AND d.ProjectId = @MvTgt AND d.Id <> @MvDocumentId AND COALESCE(d.TemplateId, v.TemplateId) = @MvTpl
    HAVING COUNT(*) + 1 > @MvLimit;
END;
IF @MvHasLimitCol = 0 AND EXISTS (SELECT 1 FROM cfg.Template t WHERE t.Id = @MvTpl AND t.SingleDocumentPerProject = 1)
   AND EXISTS (SELECT 1 FROM doc.Document d JOIN doc.Project p ON p.Id = d.ProjectId JOIN cfg.TemplateVersion v ON v.Id = p.TemplateVersionId
               WHERE d.ProjectId = @MvTgt AND d.Id <> @MvDocumentId AND COALESCE(d.TemplateId, v.TemplateId) = @MvTpl)
    INSERT #MvBlock VALUES ('singleDocument', CONCAT(N'target already has a document of template ', @MvTpl));

-- AC-42/AC-43 (AccessOwnerFoundation): in an owner-scoped project (doc.Project.DocumentAccessMode = 1) role grants act only in
-- own documents, so the owner (CreatedByUserId, unchanged by the move) must be able to edit in the target: Write (2) on the
-- project through an assignment valid today (ValidTo inclusive) - unscoped, or scoped to the target (AccessProfile.
-- MayOwnDocumentsIn; also narrowed by sheets / periods) - and no deny. Denies and grants of inactive roles are not counted;
-- such a deny is named in the warning. A role through a Windows group cannot be resolved here: assign it directly.
-- Legacy target: not a refusal, but OwnerWarning of the report (the plan is move -> owner mode). Assignments move unchanged.
DECLARE @MvSrcMode tinyint = 0, @MvTgtMode tinyint = 0, @MvOwner int, @MvOwnerBad2 nvarchar(400) = NULL, @MvOwnerWarning nvarchar(600) = NULL, @MvToday date = CONVERT(date, SYSUTCDATETIME());
IF COL_LENGTH(N'doc.Project', N'DocumentAccessMode') IS NOT NULL
    EXEC sp_executesql N'SELECT @s = DocumentAccessMode FROM doc.Project WHERE Id = @sp; SELECT @t = DocumentAccessMode FROM doc.Project WHERE Id = @tp;',
         N'@sp int, @tp int, @s tinyint OUTPUT, @t tinyint OUTPUT', @sp = @MvSrc, @tp = @MvTgt, @s = @MvSrcMode OUTPUT, @t = @MvTgtMode OUTPUT;
SELECT @MvOwner = CreatedByUserId FROM doc.Document WHERE Id = @MvDocumentId;
DECLARE @MvOwn TABLE (RoleId int NOT NULL, RoleActive bit NOT NULL, Narrowed bit NOT NULL, Level tinyint NOT NULL, IsDeny bit NOT NULL);
INSERT @MvOwn
SELECT ra.RoleId, r.IsActive, sc.Narrowed, rg.Level, rg.IsDeny
FROM sec.RoleAssignment ra JOIN sec.Role r ON r.Id = ra.RoleId JOIN sec.ResourceGrant rg ON rg.RoleId = ra.RoleId AND rg.ResourceKind = 0 AND rg.ResourceId = @MvTgt
CROSS APPLY (SELECT j = CASE WHEN ISJSON(ra.ScopeJson) = 1 THEN ra.ScopeJson END) js
CROSS APPLY (SELECT Narrowed = CASE WHEN ra.ScopeJson IS NOT NULL AND (EXISTS (SELECT 1 FROM OPENJSON(js.j, '$.sheets')) OR EXISTS (SELECT 1 FROM OPENJSON(js.j, '$.periods') k WHERE k.[type] <> 0)) THEN 1 ELSE 0 END) sc
WHERE ra.UserId = @MvOwner AND (ra.ValidFrom IS NULL OR ra.ValidFrom <= @MvToday) AND (ra.ValidTo IS NULL OR ra.ValidTo >= @MvToday)
  AND (ra.ScopeJson IS NULL
       OR (EXISTS (SELECT 1 FROM OPENJSON(js.j, '$.projects') x WHERE x.[value] = CONVERT(nvarchar(20), @MvTgt))
           AND NOT EXISTS (SELECT 1 FROM OPENJSON(js.j) k WHERE k.[key] NOT IN (N'projects', N'sheets', N'periods'))));
IF NOT EXISTS (SELECT 1 FROM sec.[User] WHERE Id = @MvOwner AND IsActive = 1)
    SET @MvOwnerBad2 = CONCAT(N'owner user ', @MvOwner, N' is inactive');
ELSE IF EXISTS (SELECT 1 FROM @MvOwn WHERE IsDeny = 1 AND Narrowed = 0 AND RoleActive = 1)
    SET @MvOwnerBad2 = CONCAT(N'owner user ', @MvOwner, N' is denied on the target project');
ELSE IF NOT EXISTS (SELECT 1 FROM @MvOwn o WHERE o.IsDeny = 0 AND o.Level >= 2 AND o.RoleActive = 1
                    AND (o.Narrowed = 0 OR NOT EXISTS (SELECT 1 FROM @MvOwn d WHERE d.RoleId = o.RoleId AND d.IsDeny = 1)))
    SET @MvOwnerBad2 = CONCAT(N'owner user ', @MvOwner, N' holds no direct role with Write (edit) on the target project');
IF @MvOwnerBad2 IS NOT NULL AND @MvTgtMode = 1
    INSERT #MvBlock VALUES ('ownerAccess', CONCAT(N'target is owner-scoped; ', @MvOwnerBad2));
IF @MvOwnerBad2 IS NOT NULL
    SET @MvOwnerWarning = CONCAT(N'before owner mode of the target: ', @MvOwnerBad2, N' - the owner would not edit the document');
ELSE IF EXISTS (SELECT 1 FROM @MvOwn WHERE IsDeny = 1 AND RoleActive = 0)
    SET @MvOwnerWarning = CONCAT(N'owner user ', @MvOwner, N' has a deny on the target through an INACTIVE role (the product reads grants of inactive roles too)');
-- AC-42 (Hse400DirectReference): a direct reference (cfg.FormulaDependency.SourceTemplateId) is resolved to the document of
-- that template in the reader's OWN project. Refuse when the move would silently change what a formula reads:
-- another document of the source project reads this template and nothing else there provides it, or this document reads a
-- template that has a document in the source or in the target project. (Readers in the target gaining a source is the point.)
IF COL_LENGTH(N'cfg.FormulaDependency', N'SourceTemplateId') IS NOT NULL
    EXEC sp_executesql N'
    WITH refs AS (
        SELECT DISTINCT i.DocumentId, dep.SourceTemplateId
        FROM doc.TableInstance i JOIN cfg.TableDef td ON td.Id = i.TableDefId JOIN cfg.SheetDef sd ON sd.Id = td.SheetDefId
        JOIN cfg.SheetDef sv ON sv.TemplateVersionId = sd.TemplateVersionId JOIN cfg.TableDef tv ON tv.SheetDefId = sv.Id
        JOIN cfg.FormulaDef f ON f.TableDefId = tv.Id AND f.IsDeleted = 0
        JOIN cfg.FormulaDependency dep ON dep.FormulaDefId = f.Id AND dep.SourceTemplateId IS NOT NULL),
    docs AS (
        SELECT d.Id, d.ProjectId, COALESCE(d.TemplateId, v.TemplateId) AS TemplateId
        FROM doc.Document d JOIN doc.Project p ON p.Id = d.ProjectId JOIN cfg.TemplateVersion v ON v.Id = p.TemplateVersionId
        WHERE d.ProjectId IN (@src, @tgt))
    INSERT #MvBlock (Code, Detail)
    SELECT ''directReference'', CONCAT(N''document '', r.DocumentId, N'' of the source project reads template '', @tpl, N'' of this document'')
    FROM refs r JOIN docs d ON d.Id = r.DocumentId AND d.ProjectId = @src AND d.Id <> @doc
    WHERE r.SourceTemplateId = @tpl AND NOT EXISTS (SELECT 1 FROM docs o WHERE o.ProjectId = @src AND o.TemplateId = @tpl AND o.Id <> @doc)
    UNION ALL
    SELECT ''directReference'', CONCAT(N''this document reads template '', r.SourceTemplateId, N'', which document '', o.Id, N'' of project '', o.ProjectId, N'' provides'')
    FROM refs r JOIN docs o ON o.TemplateId = r.SourceTemplateId AND o.Id <> @doc
    WHERE r.DocumentId = @doc;', N'@doc bigint, @src int, @tgt int, @tpl int', @doc = @MvDocumentId, @src = @MvSrc, @tgt = @MvTgt, @tpl = @MvTpl;

IF EXISTS (SELECT 1 FROM doc.Document WHERE ProjectId = @MvTgt AND BusinessKey = @MvKey AND Id <> @MvDocumentId)
    INSERT #MvBlock VALUES ('keyClash', @MvKey);

INSERT #MvBlock (Code, Detail)
SELECT 'periodMissing', CONCAT(N'target has no period ', k.PeriodKey)
FROM (SELECT DISTINCT PeriodKey FROM doc.TableInstance WHERE DocumentId = @MvDocumentId
      UNION
      -- owner periods of the month cells after relocation (monthly target only)
      SELECT DISTINCT (ti.PeriodKey / 100) * 100 + col.MonthNumber
      FROM doc.TableInstance ti
      JOIN cfg.TableDef td ON td.Id = ti.TableDefId AND td.LayoutKind = 0
      JOIN doc.TableRow r ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id AND r.IsDeleted = 0
      JOIN doc.CellValue cv ON cv.PeriodKey = r.PeriodKey AND cv.TableRowId = r.Id AND cv.IsEmpty = 0
      JOIN cfg.ColumnDef col ON col.Id = cv.ColumnDefId AND col.IsMonthColumn = 1 AND col.MonthNumber BETWEEN 1 AND 12
      WHERE ti.DocumentId = @MvDocumentId AND @MvTgtKind = 0) k
WHERE NOT EXISTS (SELECT 1 FROM doc.Period p WHERE p.ProjectId = @MvTgt AND p.PeriodKey = k.PeriodKey);

IF @MvSrcKind <> @MvTgtKind
   AND (EXISTS (SELECT 1 FROM wf.ApprovalState WHERE DocumentId = @MvDocumentId)
        OR EXISTS (SELECT 1 FROM wf.ApprovalEvent WHERE DocumentId = @MvDocumentId)
        OR EXISTS (SELECT 1 FROM calc.SubmissionSnapshot WHERE DocumentId = @MvDocumentId)
        OR EXISTS (SELECT 1 FROM doc.DocumentPeriodReopen WHERE DocumentId = @MvDocumentId))
    INSERT #MvBlock VALUES ('workflowKindMismatch', CONCAT(N'PeriodKind ', @MvSrcKind, N' -> ', @MvTgtKind, N' with workflow history'));

IF EXISTS (SELECT 1 FROM cfg.ColumnRenameProject WHERE ProjectId = @MvSrc)
    INSERT #MvBlock VALUES ('columnRenames', N'source project has cfg.ColumnRenameProject rows');

IF EXISTS (SELECT 1 FROM calc.CalculationRun WHERE ProjectId = @MvSrc AND DocumentId IS NULL)
    INSERT #MvBlock VALUES ('projectRuns', N'source project has project-level runs (DocumentId NULL)');

IF EXISTS (SELECT 1 FROM #MvBlock)
BEGIN
    SELECT MoveBlocker = Code, Detail FROM #MvBlock ORDER BY Code;
    -- v2 AC-11: the message carries the details too (a failing Fill drops the result set; the operator must see WHICH jobs)
    -- the longest detail last: it must not push another reason out of the message
    SELECT @MvMsg = LEFT(CONCAT(N'Move refused: ', STRING_AGG(CAST(CONCAT(Code, N' (', Detail, N')') AS nvarchar(max)), N', ')
                                                        WITHIN GROUP (ORDER BY CASE WHEN Code = 'waitingValues' THEN 1 ELSE 0 END, Code)), 2000) FROM #MvBlock;
    ROLLBACK;
    THROW 51810, @MvMsg, 1;
END;

-------------------------------------------------------------------------------------------------
-- pre-state: month values per (table, row key, month column, year) and the cell checksum of the document
-------------------------------------------------------------------------------------------------
INSERT #MvBefore (TableDefId, RowKey, ColumnDefId, Yr, Mon, ValueString, ValueNumeric, ValueDate, ValueBool, ValueRegistryEntryId, ValueUnitId)
SELECT x.TableDefId, x.RowKey, x.ColumnDefId, x.Yr, x.Mon, x.ValueString, x.ValueNumeric, x.ValueDate, x.ValueBool, x.ValueRegistryEntryId, x.ValueUnitId
FROM (SELECT ti.TableDefId, r.RowKey, cv.ColumnDefId, ti.PeriodKey / 100 AS Yr, col.MonthNumber AS Mon,
             cv.ValueString, cv.ValueNumeric, cv.ValueDate, cv.ValueBool, cv.ValueRegistryEntryId, cv.ValueUnitId,
             ROW_NUMBER() OVER (PARTITION BY ti.TableDefId, r.RowKey, cv.ColumnDefId, ti.PeriodKey / 100
                                ORDER BY CASE WHEN ti.PeriodKey = (ti.PeriodKey / 100) * 100 + col.MonthNumber THEN 0 ELSE 1 END, ti.PeriodKey) AS rn
      FROM doc.TableInstance ti
      JOIN cfg.TableDef td ON td.Id = ti.TableDefId AND td.LayoutKind = 0
      JOIN doc.TableRow r ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id AND r.IsDeleted = 0
      JOIN doc.CellValue cv ON cv.PeriodKey = r.PeriodKey AND cv.TableRowId = r.Id AND cv.IsEmpty = 0 AND cv.IsCalculated = 0
      JOIN cfg.ColumnDef col ON col.Id = cv.ColumnDefId AND col.IsMonthColumn = 1 AND col.MonthNumber BETWEEN 1 AND 12
      WHERE ti.DocumentId = @MvDocumentId AND ti.SheetCopyId IS NULL) x
WHERE x.rn = 1;

SELECT @MvCellsBefore = COUNT(*), @MvSumBefore = ISNULL(SUM(CAST(CHECKSUM(r.RowKey, cv.ColumnDefId, cv.ValueString, cv.ValueNumeric, cv.ValueDate,
                                                               cv.ValueBool, cv.ValueRegistryEntryId, cv.ValueUnitId) AS bigint)), 0)
FROM doc.TableInstance ti
JOIN doc.TableRow r ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id AND r.IsDeleted = 0
JOIN doc.CellValue cv ON cv.PeriodKey = r.PeriodKey AND cv.TableRowId = r.Id AND cv.IsEmpty = 0
WHERE ti.DocumentId = @MvDocumentId;

-------------------------------------------------------------------------------------------------
-- re-key: the document (with its own template fixed) and EVERY run of it (any status)
-------------------------------------------------------------------------------------------------
UPDATE doc.Document SET ProjectId = @MvTgt, TemplateId = @MvTpl WHERE Id = @MvDocumentId;
UPDATE calc.CalculationRun SET ProjectId = @MvTgt WHERE DocumentId = @MvDocumentId;
SET @MvRuns = @@ROWCOUNT;

-------------------------------------------------------------------------------------------------
-- Q-17 Apply for this document against the target calendar (no-op for a non-monthly target)
-------------------------------------------------------------------------------------------------
-- @@Q17@@
IF @@TRANCOUNT <> 1 THROW 51815, 'Move: Q-17 left the transaction in an unexpected state.', 1;

SELECT @MvQ17Conflicts = ISNULL(SUM(conflicts), 0), @MvQ17Copies = ISNULL(SUM(copiesWritten), 0),
       @MvQ17Locked = ISNULL(SUM(writtenToLocked), 0), @MvQ17Inst = ISNULL(SUM(instancesCreated), 0),
       @MvQ17Rows = ISNULL(SUM(rowsCreated), 0)
FROM #AccSum;
IF @MvQ17Conflicts > 0
BEGIN
    SET @MvMsg = CONCAT(N'Move: Q-17 reports ', @MvQ17Conflicts, N' conflict(s); nothing moved.');
    THROW 51811, @MvMsg, 1;
END;

-------------------------------------------------------------------------------------------------
-- non-owner month copies: removed only where equal to the owner (else abort)
-------------------------------------------------------------------------------------------------
IF @MvTgtKind = 0
BEGIN
    INSERT #MvCopy (PeriodKey, TableRowId, ColumnDefId, RowKey, IsEmpty, IsCalculated, OwnerHas, SameValue, Disp)
    SELECT cv.PeriodKey, cv.TableRowId, cv.ColumnDefId, r.RowKey, cv.IsEmpty, cv.IsCalculated,
           CASE WHEN o.IsEmpty = 0 THEN 1 ELSE 0 END,
           CASE WHEN o.IsEmpty = 0 AND EXISTS (SELECT cv.ValueString, cv.ValueNumeric, cv.ValueDate, cv.ValueBool, cv.ValueRegistryEntryId, cv.ValueUnitId
                                              INTERSECT
                                              SELECT o.ValueString, o.ValueNumeric, o.ValueDate, o.ValueBool, o.ValueRegistryEntryId, o.ValueUnitId)
                THEN 1 ELSE 0 END,
           CAST(COALESCE(cv.ValueString, n.s, CONVERT(nvarchar(30), cv.ValueDate, 126),
                         CASE cv.ValueBool WHEN 1 THEN N'true' WHEN 0 THEN N'false' END,
                         CONVERT(nvarchar(20), cv.ValueRegistryEntryId), CONVERT(nvarchar(20), cv.ValueUnitId)) AS nvarchar(1000))
    FROM doc.TableInstance ti
    JOIN cfg.TableDef td ON td.Id = ti.TableDefId AND td.LayoutKind = 0
    JOIN doc.TableRow r ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id AND r.IsDeleted = 0
    JOIN doc.CellValue cv ON cv.PeriodKey = r.PeriodKey AND cv.TableRowId = r.Id
    JOIN cfg.ColumnDef col ON col.Id = cv.ColumnDefId AND col.IsMonthColumn = 1 AND col.MonthNumber BETWEEN 1 AND 12
    CROSS APPLY (SELECT OwnerKey = (ti.PeriodKey / 100) * 100 + col.MonthNumber) k
    OUTER APPLY (SELECT TOP (1) ocv.IsEmpty, ocv.ValueString, ocv.ValueNumeric, ocv.ValueDate, ocv.ValueBool, ocv.ValueRegistryEntryId, ocv.ValueUnitId
                 FROM doc.TableInstance oti
                 JOIN doc.TableRow orow ON orow.PeriodKey = oti.PeriodKey AND orow.TableInstanceId = oti.Id AND orow.IsDeleted = 0 AND orow.RowKey = r.RowKey
                 JOIN doc.CellValue ocv ON ocv.PeriodKey = orow.PeriodKey AND ocv.TableRowId = orow.Id AND ocv.ColumnDefId = cv.ColumnDefId
                 WHERE oti.DocumentId = @MvDocumentId AND oti.TableDefId = ti.TableDefId AND oti.PeriodKey = k.OwnerKey AND oti.SheetCopyId IS NULL) o
    CROSS APPLY (SELECT t = CONVERT(nvarchar(60), cv.ValueNumeric)) a
    CROSS APPLY (SELECT z = REPLACE(RTRIM(REPLACE(a.t, N'0', N' ')), N' ', N'0')) z
    CROSS APPLY (SELECT s = CASE WHEN a.t IS NULL THEN NULL WHEN CHARINDEX(N'.', a.t) = 0 THEN a.t
                                 WHEN RIGHT(z.z, 1) = N'.' THEN LEFT(z.z, LEN(z.z) - 1) ELSE z.z END) n
    WHERE ti.DocumentId = @MvDocumentId AND ti.SheetCopyId IS NULL AND ti.PeriodKey <> k.OwnerKey
      AND EXISTS (SELECT 1 FROM doc.Period p WHERE p.ProjectId = @MvTgt AND p.PeriodKey = k.OwnerKey);

    SELECT @MvCalcCopiesKept = COUNT(*) FROM #MvCopy WHERE IsCalculated = 1;
    SELECT @MvMismatch = COUNT(*) FROM #MvCopy WHERE IsCalculated = 0 AND IsEmpty = 0 AND SameValue = 0;
    IF @MvMismatch > 0
    BEGIN
        SELECT TOP (50) MoveCopyDiffers = PeriodKey, RowKey, ColumnDefId, Disp, OwnerHas FROM #MvCopy
        WHERE IsCalculated = 0 AND IsEmpty = 0 AND SameValue = 0 ORDER BY PeriodKey, RowKey, ColumnDefId;
        SET @MvMsg = CONCAT(N'Move: ', @MvMismatch, N' non-owner month copy(ies) differ from the owner; nothing moved.');
        THROW 51812, @MvMsg, 1;
    END;

    SET @MvNow = CONVERT(datetime2(3), SYSUTCDATETIME());
    INSERT aud.CellChange (ChangedAt, PeriodKey, DocumentId, TableRowId, RowKey, ColumnDefId, OldValue, NewValue,
                           ChangedByUserId, Origin, IsLateEdit, CorrelationId, IsOutOfWindow, IsOverwrite)
    SELECT @MvNow, PeriodKey, @MvDocumentId, TableRowId, RowKey, ColumnDefId, Disp, NULL, @MvUserId, N'Migration', 0, @MvCorrelationId, 0, 0
    FROM #MvCopy WHERE IsCalculated = 0 AND IsEmpty = 0;

    DELETE cv
    FROM doc.CellValue cv
    JOIN #MvCopy c ON c.PeriodKey = cv.PeriodKey AND c.TableRowId = cv.TableRowId AND c.ColumnDefId = cv.ColumnDefId
    WHERE c.IsCalculated = 0;
    SET @MvRemoved = @@ROWCOUNT;
END;

-------------------------------------------------------------------------------------------------
-- checks
-------------------------------------------------------------------------------------------------
-- this document must be consistent (abort); the whole database is reported (live W-9 expects 0)
DECLARE @MvProjectMismatch int = (SELECT COUNT(*) FROM calc.CalculationRun r JOIN doc.Document d ON d.Id = r.DocumentId WHERE r.ProjectId <> d.ProjectId AND d.Id = @MvDocumentId);
DECLARE @MvProjectMismatchAll int = (SELECT COUNT(*) FROM calc.CalculationRun r JOIN doc.Document d ON d.Id = r.DocumentId WHERE r.ProjectId <> d.ProjectId);

IF @MvTgtKind = 0
BEGIN
    SELECT @MvNonOwner = COUNT(*)
    FROM doc.TableInstance ti
    JOIN cfg.TableDef td ON td.Id = ti.TableDefId AND td.LayoutKind = 0
    JOIN doc.TableRow r ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id AND r.IsDeleted = 0
    JOIN doc.CellValue cv ON cv.PeriodKey = r.PeriodKey AND cv.TableRowId = r.Id AND cv.IsEmpty = 0 AND cv.IsCalculated = 0
    JOIN cfg.ColumnDef col ON col.Id = cv.ColumnDefId AND col.IsMonthColumn = 1 AND col.MonthNumber BETWEEN 1 AND 12
    WHERE ti.DocumentId = @MvDocumentId AND ti.SheetCopyId IS NULL AND ti.PeriodKey <> (ti.PeriodKey / 100) * 100 + col.MonthNumber;

    SELECT @MvOwnerBad = COUNT(*)
    FROM #MvBefore b
    WHERE NOT EXISTS (
        SELECT 1
        FROM doc.TableInstance oti
        JOIN doc.TableRow orow ON orow.PeriodKey = oti.PeriodKey AND orow.TableInstanceId = oti.Id AND orow.IsDeleted = 0 AND orow.RowKey = b.RowKey
        JOIN doc.CellValue ocv ON ocv.PeriodKey = orow.PeriodKey AND ocv.TableRowId = orow.Id AND ocv.ColumnDefId = b.ColumnDefId AND ocv.IsEmpty = 0
        WHERE oti.DocumentId = @MvDocumentId AND oti.TableDefId = b.TableDefId AND oti.PeriodKey = b.Yr * 100 + b.Mon AND oti.SheetCopyId IS NULL
          AND EXISTS (SELECT ocv.ValueString, ocv.ValueNumeric, ocv.ValueDate, ocv.ValueBool, ocv.ValueRegistryEntryId, ocv.ValueUnitId
                      INTERSECT
                      SELECT b.ValueString, b.ValueNumeric, b.ValueDate, b.ValueBool, b.ValueRegistryEntryId, b.ValueUnitId));
END;

IF @MvOwnerBad > 0
BEGIN
    SET @MvMsg = CONCAT(N'Move: ', @MvOwnerBad, N' month value(s) are not in their owner period after relocation; nothing moved.');
    THROW 51813, @MvMsg, 1;
END;

IF @MvProjectMismatch > 0
BEGIN
    SET @MvMsg = CONCAT(N'Move: ', @MvProjectMismatch, N' calc.CalculationRun row(s) with ProjectId <> document project; nothing moved.');
    THROW 51814, @MvMsg, 1;
END;

SELECT @MvWaitAfter = COUNT(*), @MvWaitSumAfter = ISNULL(SUM(CAST(CHECKSUM(PeriodKey, TableInstanceId, RowKey, ColumnDefId, Origin, CAST(RowVersion AS binary(8))) AS bigint)), 0)
FROM ext.WaitingCellValue WHERE DocumentId = @MvDocumentId;
IF @MvWaitAfter <> @MvWaitBefore OR @MvWaitSumAfter <> @MvWaitSumBefore
BEGIN
    SET @MvMsg = CONCAT(N'Move: the waiting values of the document changed during the move (', @MvWaitBefore, N' -> ', @MvWaitAfter, N'); nothing moved.');
    THROW 51844, @MvMsg, 1;
END;

SELECT @MvCellsAfter = COUNT(*), @MvSumAfter = ISNULL(SUM(CAST(CHECKSUM(r.RowKey, cv.ColumnDefId, cv.ValueString, cv.ValueNumeric, cv.ValueDate,
                                                             cv.ValueBool, cv.ValueRegistryEntryId, cv.ValueUnitId) AS bigint)), 0)
FROM doc.TableInstance ti
JOIN doc.TableRow r ON r.PeriodKey = ti.PeriodKey AND r.TableInstanceId = ti.Id AND r.IsDeleted = 0
JOIN doc.CellValue cv ON cv.PeriodKey = r.PeriodKey AND cv.TableRowId = r.Id AND cv.IsEmpty = 0
WHERE ti.DocumentId = @MvDocumentId;

-------------------------------------------------------------------------------------------------
-- audit event + report
-------------------------------------------------------------------------------------------------
DECLARE @MvDetails nvarchar(max) = (
    SELECT documentId = @MvDocumentId, documentKey = @MvKey, templateId = @MvTpl, templateIdWasNull = @MvTplWasNull,
           fromProjectId = @MvSrc, fromProjectCode = @MvSrcCode, toProjectId = @MvTgt, toProjectCode = @MvTargetProjectCode,
           reason = @MvReason, runsRekeyed = @MvRuns, q17CopiesWritten = @MvQ17Copies, q17WrittenToLocked = @MvQ17Locked,
           q17InstancesCreated = @MvQ17Inst, q17RowsCreated = @MvQ17Rows, nonOwnerCopiesRemoved = @MvRemoved,
           cellsBefore = @MvCellsBefore, cellsAfter = @MvCellsAfter, waitingValuesKept = @MvWaitAfter, correlationId = @MvCorrelationId,
           originalLogin = ORIGINAL_LOGIN()
    FOR JSON PATH, WITHOUT_ARRAY_WRAPPER);

INSERT aud.SecurityEvent (ChangedAt, EventType, TargetUserId, TargetRoleId, DetailsJson, ChangedByUserId, CorrelationId)
VALUES (CONVERT(datetime2(3), SYSUTCDATETIME()), N'DocumentMovedToProject', NULL, NULL, @MvDetails, @MvUserId, @MvCorrelationId);
DECLARE @MvEventId bigint = SCOPE_IDENTITY();

-------------------------------------------------------------------------------------------------
-- AC-28: the post-move state, in this transaction and under these locks, into the pre-image database (Post<doc>_*).
-- Reverse compares the current state with it: whatever differs is work done after the move. The list of tables must
-- equal the one in Reverse-Move.sql (Reverse refuses 51842 otherwise).
-------------------------------------------------------------------------------------------------
IF @MvMode = 'Apply'
BEGIN
    DECLARE @MvPost TABLE (Ord int IDENTITY, Src nvarchar(128), Doc nvarchar(max));
    DECLARE @MvByInst nvarchar(400) = N'EXISTS (SELECT 1 FROM doc.TableInstance i WHERE i.PeriodKey = s.PeriodKey AND i.Id = s.TableInstanceId AND i.DocumentId = @d)',
            @MvByRow nvarchar(400) = N'EXISTS (SELECT 1 FROM doc.TableRow r JOIN doc.TableInstance i ON i.PeriodKey = r.PeriodKey AND i.Id = r.TableInstanceId WHERE r.PeriodKey = s.PeriodKey AND r.Id = s.TableRowId AND i.DocumentId = @d)',
            @MvByDoc nvarchar(400) = N's.DocumentId = @d';
    INSERT @MvPost (Src, Doc) VALUES
        -- restored / overwritten by Reverse
        (N'doc.TableInstance', @MvByDoc), (N'doc.TableRow', @MvByInst), (N'doc.CellValue', @MvByRow), (N'doc.CellStyle', @MvByRow),
        (N'doc.CellFormulaOverride', @MvByInst), (N'doc.DocumentPeriodReopen', @MvByDoc),
        -- not touched by Reverse, must not have changed (51839)
        (N'wf.ApprovalState', @MvByDoc), (N'wf.ApprovalEvent', @MvByDoc), (N'doc.EditAssignment', @MvByDoc),
        (N'doc.EditAssignmentRecipient', N'EXISTS (SELECT 1 FROM doc.EditAssignment a WHERE a.Id = s.AssignmentId AND a.DocumentId = @d)'),
        (N'doc.RowLock', @MvByDoc), (N'doc.CellPermitPart', @MvByDoc), (N'doc.PermitSegment', @MvByDoc), (N'doc.TableDiscussion', @MvByDoc),
        (N'doc.TableDiscussionMessage', @MvByDoc), (N'doc.TableDiscussionMention', @MvByDoc), (N'doc.DocumentSheet', @MvByDoc),
        (N'calc.SubmissionSnapshot', @MvByDoc);
    DECLARE @MvPoOrd int = 1, @MvPoMax int = (SELECT MAX(Ord) FROM @MvPost), @MvPoSrc nvarchar(128), @MvPoDoc nvarchar(max),
            @MvPoCols nvarchar(max), @MvPoDst nvarchar(400), @MvPoSql nvarchar(max);
    WHILE @MvPoOrd <= @MvPoMax
    BEGIN
        SELECT @MvPoSrc = Src, @MvPoDoc = Doc, @MvPoDst = CONCAT(QUOTENAME(@MvPreImage), N'.dbo.Post', @MvDocumentId, N'_', REPLACE(Src, N'.', N'_'))
        FROM @MvPost WHERE Ord = @MvPoOrd;
        SELECT @MvPoCols = STRING_AGG(CAST(N's.' + QUOTENAME(c.name) AS nvarchar(max)), N', ') WITHIN GROUP (ORDER BY c.column_id)
        FROM sys.columns c JOIN sys.types ty ON ty.user_type_id = c.user_type_id
        WHERE c.object_id = OBJECT_ID(@MvPoSrc) AND ty.name <> N'timestamp' AND c.name NOT IN (N'PayloadJson', N'MethodologyVersionsJson');
        SET @MvPoSql = N'DROP TABLE IF EXISTS ' + @MvPoDst + N'; SELECT ' + @MvPoCols + N' INTO ' + @MvPoDst + N' FROM ' + @MvPoSrc + N' s WHERE ' + @MvPoDoc + N';';
        EXEC sp_executesql @MvPoSql, N'@d bigint', @d = @MvDocumentId;
        SET @MvPoOrd += 1;
    END;
    SET @MvPoDst = CONCAT(QUOTENAME(@MvPreImage), N'.dbo.Post', @MvDocumentId, N'_Manifest');
    SET @MvPoSql = N'DROP TABLE IF EXISTS ' + @MvPoDst + N'; SELECT EventId = @e, ProjectId = @p, TemplateId = @t, RecordedAt = SYSUTCDATETIME(),'
        + N' CellChangeId = (SELECT ISNULL(MAX(Id), 0) FROM aud.CellChange) INTO ' + @MvPoDst + N';';
    EXEC sp_executesql @MvPoSql, N'@e bigint, @p int, @t int', @e = @MvEventId, @p = @MvTgt, @t = @MvTpl;
END;

SELECT MoveReport = @MvMode, DatabaseName = DB_NAME(), DocumentId = @MvDocumentId, DocumentKey = @MvKey, TemplateId = @MvTpl,
       TemplateIdWasNull = @MvTplWasNull, FromProject = @MvSrcCode, FromPeriodKind = @MvSrcKind, ToProject = @MvTargetProjectCode,
       ToPeriodKind = @MvTgtKind, RunsRekeyed = @MvRuns, Q17Conflicts = @MvQ17Conflicts, Q17CopiesWritten = @MvQ17Copies,
       Q17WrittenToLocked = @MvQ17Locked, Q17InstancesCreated = @MvQ17Inst, Q17RowsCreated = @MvQ17Rows,
       NonOwnerCopiesRemoved = @MvRemoved, CalculatedCopiesKept = @MvCalcCopiesKept, NonOwnerCopiesLeft = @MvNonOwner,
       OwnerMismatch = @MvOwnerBad, ProjectMismatch = @MvProjectMismatch, ProjectMismatchAllDocuments = @MvProjectMismatchAll, MonthValuesBefore = (SELECT COUNT(*) FROM #MvBefore),
       CellsBefore = @MvCellsBefore, CellsAfter = @MvCellsAfter, ChecksumBefore = @MvSumBefore, ChecksumAfter = @MvSumAfter, WaitingValuesKept = @MvWaitAfter,
       FromAccessMode = @MvSrcMode, ToAccessMode = @MvTgtMode, OwnerUserId = @MvOwner, OwnerWarning = @MvOwnerWarning, CorrelationId = @MvCorrelationId;

-- rights delta (M1, review L-4): effective project access = an allow grant and no deny grant on the project, through an
-- active assignment; scoped assignments (ScopeJson) are listed separately - they apply only inside their scope.
;WITH a AS (
    SELECT ra.UserId, rg.ResourceId AS ProjectId, rg.IsDeny, CASE WHEN ra.ScopeJson IS NULL THEN 0 ELSE 1 END AS Scoped
    FROM sec.ResourceGrant rg
    JOIN sec.RoleAssignment ra ON ra.RoleId = rg.RoleId
    WHERE rg.ResourceKind = 0 AND rg.ResourceId IN (@MvSrc, @MvTgt) AND ra.UserId IS NOT NULL
      AND (rg.IsDeny = 1 OR rg.Level > 0) AND (ra.ValidTo IS NULL OR ra.ValidTo > SYSUTCDATETIME())),
g AS (
    SELECT UserId, ProjectId, MAX(Scoped) AS Scoped FROM a
    WHERE IsDeny = 0 AND NOT EXISTS (SELECT 1 FROM a d WHERE d.IsDeny = 1 AND d.UserId = a.UserId AND d.ProjectId = a.ProjectId)
    GROUP BY UserId, ProjectId)
SELECT RightsDelta = CASE WHEN s.UserId IS NOT NULL THEN 'lose' ELSE 'gain' END, UserId = COALESCE(s.UserId, t.UserId),
       ScopedAssignment = COALESCE(s.Scoped, t.Scoped)
FROM (SELECT UserId, Scoped FROM g WHERE ProjectId = @MvSrc) s
FULL JOIN (SELECT UserId, Scoped FROM g WHERE ProjectId = @MvTgt) t ON t.UserId = s.UserId
WHERE s.UserId IS NULL OR t.UserId IS NULL
ORDER BY 1, 2;
IF @MvMode = 'Apply' COMMIT; ELSE ROLLBACK;
