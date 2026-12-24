/*
  R4: months approved before the update hold no copy of their result bindings yet (wf.ApprovalState.ApprovedBindingSetId is
  NULL), so a binding change would still reach them. This script gives them the bindings that apply today; earlier ones are
  stored nowhere, therefore what such a month shows does not change now.
  They hold no row mark either (ApprovedRowMark is NULL), so nothing tells their rows from the rows added to the year later. The
  script works the mark out from the row journal (aud.RowChange). Rows added to the year after the approval are then hidden in the
  approved month (doc.TableRow.IsDeleted) and recorded in wf.ApprovedHiddenRow: returning the month to work shows them again, with
  their keys and values. A row with an entered value is never hidden, and the first month keeps the rows of the whole year.

  1. DryRun writes nothing. It prints the list and its token. The owner of the data reads the list.
  2. Apply needs that token (the dry run takes any word: sqlcmd refuses an empty value). If the approvals, the bindings or the rows changed since the list was made, the token differs and nothing
     is written: make the list again. Everything is written in one transaction, so an interrupted run leaves nothing half done
     and is simply started again. A second Apply finds nothing to do.

  Run Apply while the application is still stopped for the update. The dry run locks nothing and may run at any time.

    sqlcmd -S <server> -E -d <database> -I -b -W -s ";" -v Database="<database>" Mode="DryRun" Token="none" -i Freeze-ApprovedBindings.sql -o list.txt
    sqlcmd -S <server> -E -d <database> -I -b -W -s ";" -v Database="<database>" Mode="Apply" Token="<token of the list>" -i Freeze-ApprovedBindings.sql

  Database must be the name of the database the connection is in: so nobody writes into another one by mistake. Any name is
  accepted; whether it is an ECR database with this update is read from its content.

  Result sets: 1 = per sheet of a template version: approvals to freeze, bindings, approvals with a binding changed after the
  approval; 2 = those approvals one by one; 3 = approvals that are not touched and why (archived: the archive has its own copy,
  usp_RestoreYear uses it; noApproval: the version works without approval); 4 = rows of year tables that need a look, see below;
  5 = totals and the token.

  Finding in result set 4, per approved month and row (rows of the template are never listed). Hide = 1: Apply hides the row in the
  month; HiddenRows in the totals is their number.
    addedLater         - added to the year after the approval: from now on it does not count as a row of this month
    hasValues          - the same, but this month has a value entered in the row: the row stays and goes on counting
    cannotTell         - the journal cannot tell whether the row or the approval came first: the row goes on counting
    journalStartsLater - the month was approved before the journal began, or has no approval time: every row goes on counting (one line
                         per month, without a row)
    notInMonth         - the year has the row, the approved month does not: the month stays as it is, reopening it adds the row
  The list has document and template names: do not publish it. ASCII only.
*/
-- A refusal ends the script even where -b was forgotten: without this sqlcmd goes on with the next batch.
:on error exit
SET NOCOUNT ON;
SET XACT_ABORT ON;
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET LOCK_TIMEOUT 60000;

-- BEGIN guard: a batch of its own, because the next one does not compile on a database without the new columns.
DECLARE @frzOurs int = 0;
IF OBJECT_ID(N'dbo.__EFMigrationsHistory', N'U') IS NOT NULL AND COL_LENGTH(N'wf.ApprovalState', N'ApprovedBindingSetId') IS NOT NULL
    EXEC sp_executesql N'SELECT @n = COUNT(*) FROM dbo.__EFMigrationsHistory WHERE MigrationId LIKE N''%[_]R4[_]ApprovedMonthContent'';',
                       N'@n int OUTPUT', @n = @frzOurs OUTPUT;
IF @frzOurs = 0 THROW 51902, 'Freeze: this is not an ECR database with the update that stores the bindings of an approval.', 1;
IF DB_NAME() <> N'$(Database)' THROW 51903, 'Freeze: Database is not the database of this connection.', 1;
IF '$(Mode)' NOT IN ('DryRun', 'Apply') THROW 51901, 'Freeze: Mode must be DryRun or Apply.', 1;
-- END guard
GO

DECLARE @frzMode varchar(10) = '$(Mode)', @frzToken varchar(64) = '$(Token)';

DECLARE @frz TABLE (Grp int NOT NULL PRIMARY KEY, SheetDefId int NOT NULL, ContentHash binary(32) NULL, SetId int NULL);
DECLARE @frzItem TABLE (Grp int NOT NULL, BindingId int NOT NULL, TableDefId int NOT NULL, ColumnDefId int NOT NULL,
                        MethodologyId int NOT NULL, OutputCode nvarchar(64) NOT NULL, MatchJson nvarchar(max) NOT NULL,
                        PRIMARY KEY (Grp, BindingId));
DECLARE @frzNew TABLE (Id int NOT NULL PRIMARY KEY, SheetDefId int NOT NULL, ContentHash binary(32) NOT NULL);
DECLARE @frzState TABLE (StateId bigint NOT NULL PRIMARY KEY, SheetDefId int NOT NULL, ApprovedAt datetime2 NULL,
                         Skipped varchar(20) NULL, ChangedAfter bit NOT NULL DEFAULT 0, NeedsSet bit NOT NULL, NeedsMark bit NOT NULL);

-- Only Apply keeps others away, by locks it holds to its end: first the approvals, then the bindings. The dry run locks nothing;
-- whatever changes after it gives another token.
IF @frzMode = 'Apply'
BEGIN
    BEGIN TRANSACTION;
    DECLARE @frzHold bigint = (SELECT COUNT_BIG(*) FROM wf.ApprovalState WITH (UPDLOCK, HOLDLOCK)
                              WHERE Status = 2);
    SET @frzHold = (SELECT COUNT_BIG(*) FROM cfg.CalculationBinding WITH (HOLDLOCK) WHERE IsActive = 1);
END;

INSERT INTO @frzState (StateId, SheetDefId, ApprovedAt, Skipped, NeedsSet, NeedsMark)
SELECT a.Id, a.SheetDefId, a.ApprovedAt,
       CASE WHEN v.WorkflowMode <> 0 THEN 'noApproval'
            -- the archive of the month has its own copy; a document that still lives in the working tables does not use it
            WHEN EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod m WHERE m.PeriodKey = a.PeriodKey)
                 AND NOT EXISTS (SELECT 1 FROM doc.TableInstance ti JOIN cfg.TableDef t ON t.Id = ti.TableDefId
                                 WHERE ti.PeriodKey = a.PeriodKey AND ti.DocumentId = a.DocumentId AND t.SheetDefId = a.SheetDefId)
            THEN 'archived' END,
       CASE WHEN a.ApprovedBindingSetId IS NULL THEN 1 ELSE 0 END, CASE WHEN a.ApprovedRowMark IS NULL THEN 1 ELSE 0 END
FROM   wf.ApprovalState a
JOIN   cfg.SheetDef sd ON sd.Id = a.SheetDefId
JOIN   cfg.TemplateVersion v ON v.Id = sd.TemplateVersionId
WHERE  a.Status = 2
  AND  (a.ApprovedBindingSetId IS NULL OR a.ApprovedRowMark IS NULL
        -- or the month has its mark and got rows after it all the same: the build before this one still added them
        OR (a.SheetCopyId IS NULL
            AND EXISTS (SELECT 1
                        FROM   cfg.TableDef t
                        JOIN   doc.TableInstance ti ON ti.PeriodKey = a.PeriodKey AND ti.DocumentId = a.DocumentId AND ti.TableDefId = t.Id
                                                   AND ti.SheetCopyId IS NULL
                        JOIN   doc.TableRow own ON own.PeriodKey = ti.PeriodKey AND own.TableInstanceId = ti.Id
                        WHERE  t.SheetDefId = a.SheetDefId AND t.IsDeleted = 0 AND (t.LayoutKind = 0 OR (t.LayoutKind = 3 AND v.Layout = 1))
                          AND  own.IsDeleted = 0 AND own.RowDefId IS NULL AND own.Id > a.ApprovedRowMark
                          AND  a.PeriodKey > (SELECT MIN(p.PeriodKey) FROM doc.Document d JOIN doc.Period p ON p.ProjectId = d.ProjectId
                                              WHERE d.Id = a.DocumentId AND p.PeriodKey / 100 = a.PeriodKey / 100))));

-- One group per sheet: today every month of a sheet follows the same live bindings.
INSERT INTO @frz (Grp, SheetDefId)
SELECT DISTINCT SheetDefId, SheetDefId FROM @frzState WHERE Skipped IS NULL AND NeedsSet = 1;

INSERT INTO @frzItem (Grp, BindingId, TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson)
SELECT g.Grp, b.Id, b.TableDefId, b.ColumnDefId, b.MethodologyId, b.OutputCode, b.MatchJson
FROM   @frz g
JOIN   cfg.TableDef t ON t.SheetDefId = g.SheetDefId
JOIN   cfg.CalculationBinding b ON b.TableDefId = t.Id
WHERE  b.IsActive = 1;

UPDATE s
SET    s.ChangedAfter = 1
FROM   @frzState s
WHERE  s.Skipped IS NULL AND s.NeedsSet = 1
  AND  EXISTS (SELECT 1
               FROM   aud.StructureChange c
               JOIN   cfg.CalculationBinding b ON b.Id = c.EntityId
               JOIN   cfg.TableDef t ON t.Id = b.TableDefId
               WHERE  c.EntityType = N'cfg.CalculationBinding' AND t.SheetDefId = s.SheetDefId AND c.ChangedAt > s.ApprovedAt);

-- BEGIN row marks: which rows an approval holds. Row ids and time grow together, so the row journal gives the border: Low = the largest
-- id it knows at the approval, High = the first row added after it. The journal is read once, whatever the number of approvals.
DROP TABLE IF EXISTS #frzRow, #frzMark;
CREATE TABLE #frzMark (StateId bigint NOT NULL PRIMARY KEY, DocumentId bigint NOT NULL, SheetDefId int NOT NULL, PeriodKey int NOT NULL,
                       IsOriginal bit NOT NULL, ApprovedAt datetime2(3) NULL, Low bigint NULL, High bigint NULL, Mark bigint NULL,
                       Known bit NOT NULL);
INSERT INTO #frzMark (StateId, DocumentId, SheetDefId, PeriodKey, IsOriginal, ApprovedAt, Known)
SELECT a.Id, a.DocumentId, a.SheetDefId, a.PeriodKey, CASE WHEN a.SheetCopyId IS NULL THEN 1 ELSE 0 END, a.ApprovedAt,
       CASE WHEN a.ApprovedRowMark IS NULL THEN 0 ELSE 1 END
FROM   @frzState s
JOIN   wf.ApprovalState a ON a.Id = s.StateId
WHERE  s.Skipped IS NULL;

WITH e AS (
    SELECT ChangedAt AS At, 0 AS Moment, TableRowId AS Id, CASE WHEN Action = 1 THEN TableRowId END AS AddedId FROM aud.RowChange
    UNION ALL
    SELECT DISTINCT ApprovedAt, 1, NULL, NULL FROM #frzMark WHERE ApprovedAt IS NOT NULL AND Known = 0),
b AS (
    SELECT At, Moment, MAX(Id) OVER (ORDER BY At, Moment ROWS UNBOUNDED PRECEDING) AS Low,
           MIN(AddedId) OVER (ORDER BY At DESC, Moment DESC ROWS UNBOUNDED PRECEDING) AS High
    FROM   e)
UPDATE m
SET    m.Low = b.Low, m.High = b.High
FROM   #frzMark m
JOIN   b ON b.Moment = 1 AND b.At = m.ApprovedAt
WHERE  m.Known = 0;

-- Two saves at the same moment can be journalled the other way round: then the first LARGER id counts.
UPDATE m
SET    m.High = (SELECT MIN(c.TableRowId) FROM aud.RowChange c WHERE c.Action = 1 AND c.ChangedAt > m.ApprovedAt AND c.TableRowId > m.Low)
FROM   #frzMark m
WHERE  m.High <= m.Low;

-- NULL = the present mark: nothing in the month counts as later. For an approval without time, older than the journal, with no row
-- added after it, and for a sheet copy (its rows are its own).
UPDATE #frzMark SET Mark = High - 1 WHERE IsOriginal = 1 AND Low IS NOT NULL AND High IS NOT NULL;

-- A mark that is there is certain: no journal, no doubt.
UPDATE m SET m.Low = a.ApprovedRowMark, m.Mark = a.ApprovedRowMark
FROM   #frzMark m JOIN wf.ApprovalState a ON a.Id = m.StateId
WHERE  m.Known = 1;

-- Tables with rows of the whole year: the first month holds the rows, another month has a row with the same key.
CREATE TABLE #frzRow (StateId bigint NOT NULL, TableDefId int NOT NULL, RowId bigint NOT NULL, RowKey nvarchar(100) COLLATE DATABASE_DEFAULT NOT NULL,
                      MonthRowId bigint NULL, Finding varchar(20) NOT NULL, PRIMARY KEY (StateId, RowId));
INSERT INTO #frzRow (StateId, TableDefId, RowId, RowKey, MonthRowId, Finding)
SELECT x.StateId, x.TableDefId, x.RowId, x.RowKey, x.MonthRowId, x.Finding
FROM  (SELECT m.StateId, t.Id AS TableDefId, r.Id AS RowId, r.RowKey, own.Id AS MonthRowId,
              CASE WHEN own.Id IS NULL
                        THEN CASE WHEN m.Known = 0 AND v.Layout = 1 AND r.Id <= ISNULL(m.Mark, r.Id) THEN 'notInMonth' END
                   WHEN m.Low IS NULL THEN 'journalStartsLater'
                   WHEN r.Id > m.Mark AND own.Id > m.Mark THEN 'addedLater'
                   WHEN r.Id > m.Low AND own.Id > m.Low THEN 'cannotTell' END AS Finding
       FROM   #frzMark m
       JOIN   doc.Document d ON d.Id = m.DocumentId
       CROSS APPLY (SELECT MIN(p.PeriodKey) AS FirstMonth FROM doc.Period p
                    WHERE p.ProjectId = d.ProjectId AND p.PeriodKey / 100 = m.PeriodKey / 100) y
       JOIN   cfg.SheetDef sd ON sd.Id = m.SheetDefId
       JOIN   cfg.TemplateVersion v ON v.Id = sd.TemplateVersionId
       JOIN   cfg.TableDef t ON t.SheetDefId = m.SheetDefId AND t.IsDeleted = 0 AND (t.LayoutKind = 0 OR (t.LayoutKind = 3 AND v.Layout = 1))
       JOIN   doc.TableInstance ti ON ti.PeriodKey = m.PeriodKey AND ti.DocumentId = m.DocumentId AND ti.TableDefId = t.Id AND ti.SheetCopyId IS NULL
       JOIN   doc.TableInstance fi ON fi.PeriodKey = y.FirstMonth AND fi.DocumentId = m.DocumentId AND fi.TableDefId = t.Id AND fi.SheetCopyId IS NULL
       JOIN   doc.TableRow r ON r.PeriodKey = fi.PeriodKey AND r.TableInstanceId = fi.Id AND r.IsDeleted = 0 AND r.RowDefId IS NULL
       LEFT JOIN doc.TableRow own ON own.PeriodKey = ti.PeriodKey AND own.TableInstanceId = ti.Id AND own.RowKey = r.RowKey AND own.IsDeleted = 0
       WHERE  m.IsOriginal = 1) x
WHERE  x.Finding IS NOT NULL
OPTION (RECOMPILE);

-- Somebody entered a value in such a row of the month itself: the row is never taken away, it is only listed. The mark is one number for
-- the month, so it has to be above that row; the other rows added later are hidden all the same.
UPDATE r
SET    r.Finding = 'hasValues'
FROM   #frzRow r
JOIN   #frzMark m ON m.StateId = r.StateId
WHERE  r.Finding = 'addedLater' AND r.MonthRowId <> r.RowId
  AND  EXISTS (SELECT 1 FROM doc.CellValue c
               WHERE c.PeriodKey = m.PeriodKey AND c.TableRowId = r.MonthRowId AND c.IsEmpty = 0 AND c.IsCalculated = 0);
UPDATE m SET m.Mark = NULL FROM #frzMark m WHERE EXISTS (SELECT 1 FROM #frzRow r WHERE r.StateId = m.StateId AND r.Finding = 'hasValues');
-- END row marks

DECLARE @frzList varchar(64) = CONVERT(varchar(64), HASHBYTES('SHA2_256', CONCAT(
    (SELECT CONCAT(StateId, N'|', SheetDefId, N'|', CONVERT(varchar(30), ApprovedAt, 126), N'|', NeedsSet, NeedsMark, N';') AS [text()]
     FROM   @frzState WHERE Skipped IS NULL ORDER BY StateId
     FOR XML PATH(N''), TYPE).value(N'(./text())[1]', N'nvarchar(max)'), N'#',
    (SELECT CONCAT(StateId, N'|', Mark, N';') AS [text()] FROM #frzMark ORDER BY StateId
     FOR XML PATH(N''), TYPE).value(N'(./text())[1]', N'nvarchar(max)'), N'#',
    (SELECT CONCAT(StateId, N'|', RowId, N'|', Finding, N';') AS [text()] FROM #frzRow ORDER BY StateId, RowId
     FOR XML PATH(N''), TYPE).value(N'(./text())[1]', N'nvarchar(max)'), N'#',
    (SELECT CONVERT(nvarchar(64), HASHBYTES('SHA2_256', CONCAT(
                Grp, N'|', BindingId, N'|', ColumnDefId, N'|', MethodologyId, N'|', OutputCode, N'|', MatchJson)), 2) AS [text()]
     FROM   @frzItem ORDER BY Grp, BindingId
     FOR XML PATH(N''), TYPE).value(N'(./text())[1]', N'nvarchar(max)'))), 2);

SELECT tp.Code AS Template, v.Version AS TemplateVersion, sd.Code AS Sheet, COUNT(*) AS Approvals,
       (SELECT COUNT(*) FROM @frzItem i WHERE i.Grp = s.SheetDefId) AS Bindings, SUM(CAST(s.ChangedAfter AS int)) AS ChangedAfterApproval
FROM   @frzState s
JOIN   cfg.SheetDef sd ON sd.Id = s.SheetDefId
JOIN   cfg.TemplateVersion v ON v.Id = sd.TemplateVersionId
JOIN   cfg.Template tp ON tp.Id = v.TemplateId
WHERE  s.Skipped IS NULL AND s.NeedsSet = 1
GROUP BY tp.Code, v.Version, sd.Code, s.SheetDefId
ORDER BY 1, 2, 3;

SELECT a.DocumentId, d.BusinessKey, sd.Code AS Sheet, a.SheetCopyId, a.PeriodKey, a.ApprovedAt
FROM   @frzState s
JOIN   wf.ApprovalState a ON a.Id = s.StateId
JOIN   doc.Document d ON d.Id = a.DocumentId
JOIN   cfg.SheetDef sd ON sd.Id = a.SheetDefId
WHERE  s.ChangedAfter = 1
ORDER BY a.DocumentId, sd.Code, a.PeriodKey;

SELECT Skipped AS NotTouched, COUNT(*) AS Approvals FROM @frzState WHERE Skipped IS NOT NULL GROUP BY Skipped;

SELECT m.DocumentId, d.BusinessKey, sd.Code AS Sheet, t.Code AS TableCode, m.PeriodKey, r.RowId, r.RowKey, r.Finding, r.Hide
FROM  (SELECT StateId, TableDefId, RowId, RowKey, Finding, CASE WHEN Finding = 'addedLater' AND MonthRowId <> RowId THEN 1 ELSE 0 END AS Hide
       FROM   #frzRow WHERE Finding <> 'journalStartsLater'
       UNION ALL
       SELECT DISTINCT StateId, NULL, NULL, NULL, Finding, 0 FROM #frzRow WHERE Finding = 'journalStartsLater') r
JOIN   #frzMark m ON m.StateId = r.StateId
JOIN   doc.Document d ON d.Id = m.DocumentId
JOIN   cfg.SheetDef sd ON sd.Id = m.SheetDefId
LEFT JOIN cfg.TableDef t ON t.Id = r.TableDefId
ORDER BY m.DocumentId, sd.Code, m.PeriodKey, t.Code, r.RowId;

SELECT @frzMode AS Mode, DB_NAME() AS DatabaseName, ISNULL(SUM(CAST(NeedsSet AS int)), 0) AS Approvals,
       ISNULL(SUM(CAST(NeedsMark AS int)), 0) AS RowMarks,
       (SELECT COUNT(*) FROM #frzRow WHERE Finding = 'addedLater' AND MonthRowId <> RowId) AS HiddenRows, @frzList AS Token
FROM   @frzState WHERE Skipped IS NULL;

IF @frzMode = 'DryRun'
    RETURN;

IF @frzToken <> @frzList
    THROW 51904, 'Freeze: the token is not the one of this list. Approvals, bindings or rows changed since the dry run: make the list again.', 1;

-- BEGIN approved-binding-set (the same text everywhere, see ApprovedBindingSetSql)
-- One hash per binding, then one of all: SQL Server 2016 joins texts only by FOR XML, and that fails on a control character.
UPDATE g
SET    g.ContentHash = HASHBYTES('SHA2_256', ISNULL(c.Content, N''))
FROM   @frz g
OUTER APPLY (SELECT (SELECT CONVERT(nvarchar(64), HASHBYTES('SHA2_256', CONCAT(
                                i.BindingId, N'|', i.TableDefId, N'|', i.ColumnDefId, N'|', i.MethodologyId, N'|',
                                DATALENGTH(i.OutputCode), N'|', i.OutputCode, N'|', i.MatchJson)), 2) AS [text()]
                     FROM   @frzItem i
                     WHERE  i.Grp = g.Grp
                     ORDER BY i.BindingId
                     FOR XML PATH(N''), TYPE).value(N'(./text())[1]', N'nvarchar(max)') AS Content) c;

UPDATE g
SET    g.SetId = s.Id
FROM   @frz g
JOIN   cfg.ApprovedBindingSet s ON s.SheetDefId = g.SheetDefId AND s.ContentHash = g.ContentHash;

IF EXISTS (SELECT 1 FROM @frz WHERE SetId IS NULL)
BEGIN
    DELETE FROM @frzNew;

    INSERT INTO cfg.ApprovedBindingSet (SheetDefId, ContentHash)
    OUTPUT inserted.Id, inserted.SheetDefId, inserted.ContentHash INTO @frzNew (Id, SheetDefId, ContentHash)
    SELECT DISTINCT g.SheetDefId, g.ContentHash
    FROM   @frz g
    WHERE  g.SetId IS NULL
      AND  NOT EXISTS (SELECT 1 FROM cfg.ApprovedBindingSet s WITH (UPDLOCK, HOLDLOCK)
                       WHERE s.SheetDefId = g.SheetDefId AND s.ContentHash = g.ContentHash);

    INSERT INTO cfg.ApprovedBindingSetItem (SetId, BindingId, TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson)
    SELECT n.Id, i.BindingId, i.TableDefId, i.ColumnDefId, i.MethodologyId, i.OutputCode, i.MatchJson
    FROM   @frzNew n
    JOIN   (SELECT SheetDefId, ContentHash, MIN(Grp) AS Grp FROM @frz WHERE SetId IS NULL GROUP BY SheetDefId, ContentHash) f
           ON f.SheetDefId = n.SheetDefId AND f.ContentHash = n.ContentHash
    JOIN   @frzItem i ON i.Grp = f.Grp;

    UPDATE g
    SET    g.SetId = s.Id
    FROM   @frz g
    JOIN   cfg.ApprovedBindingSet s ON s.SheetDefId = g.SheetDefId AND s.ContentHash = g.ContentHash
    WHERE  g.SetId IS NULL;
END;
-- END approved-binding-set

UPDATE a
SET    a.ApprovedBindingSetId = g.SetId
FROM   wf.ApprovalState a
JOIN   @frzState s ON s.StateId = a.Id
JOIN   @frz g ON g.SheetDefId = s.SheetDefId
WHERE  s.Skipped IS NULL AND a.Status = 2 AND a.ApprovedBindingSetId IS NULL;
DECLARE @frzFrozen int = @@ROWCOUNT;

-- A new approval takes its mark from the same sequence, so a row added from now on is above every mark.
DECLARE @frzPresent bigint = NEXT VALUE FOR doc.TableRowSeq;
UPDATE a
SET    a.ApprovedRowMark = ISNULL(m.Mark, @frzPresent)
FROM   wf.ApprovalState a
JOIN   #frzMark m ON m.StateId = a.Id
WHERE  a.Status = 2 AND (a.ApprovedRowMark IS NULL OR m.Mark IS NULL);
DECLARE @frzMarks int = @@ROWCOUNT;

-- The record first: a hidden row without one would be lost, because reopening finds the rows by it.
INSERT INTO wf.ApprovedHiddenRow (ApprovalStateId, TableRowId)
SELECT f.StateId, f.MonthRowId
FROM   #frzRow f
WHERE  f.Finding = 'addedLater' AND f.MonthRowId <> f.RowId
  AND  NOT EXISTS (SELECT 1 FROM wf.ApprovedHiddenRow h WHERE h.ApprovalStateId = f.StateId AND h.TableRowId = f.MonthRowId);
UPDATE r
SET    r.IsDeleted = 1
FROM   #frzRow f
JOIN   #frzMark m      ON m.StateId = f.StateId
JOIN   doc.TableRow r  ON r.PeriodKey = m.PeriodKey AND r.Id = f.MonthRowId
WHERE  f.Finding = 'addedLater' AND f.MonthRowId <> f.RowId AND r.IsDeleted = 0;

SELECT @frzFrozen AS Frozen, @frzMarks AS RowMarks, @@ROWCOUNT AS HiddenRows;
COMMIT;
