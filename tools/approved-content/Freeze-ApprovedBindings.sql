/*
  R4: months approved before the update hold no copy of their result bindings yet (wf.ApprovalState.ApprovedBindingSetId is
  NULL), so a binding change would still reach them. This script gives them the bindings that apply today; earlier ones are
  stored nowhere, therefore what such a month shows does not change now.

  1. DryRun writes nothing. It prints the list and its token. The owner of the data reads the list.
  2. Apply needs that token (the dry run takes any word: sqlcmd refuses an empty value). If the approvals or the bindings changed since the list was made, the token differs and nothing
     is written: make the list again. Everything is written in one transaction, so an interrupted run leaves nothing half done
     and is simply started again. A second Apply finds nothing to do.

  Run Apply while the application is still stopped for the update. The dry run locks nothing and may run at any time.

    sqlcmd -S <server> -E -d <database> -I -b -W -s ";" -v Database="<database>" Mode="DryRun" Token="none" -i Freeze-ApprovedBindings.sql -o list.txt
    sqlcmd -S <server> -E -d <database> -I -b -W -s ";" -v Database="<database>" Mode="Apply" Token="<token of the list>" -i Freeze-ApprovedBindings.sql

  Database must be the name of the database the connection is in: so nobody writes into another one by mistake. Any name is
  accepted; whether it is an ECR database with this update is read from its content.

  Result sets: 1 = per sheet of a template version: approvals to freeze, bindings, approvals with a binding changed after the
  approval; 2 = those approvals one by one; 3 = approvals that are not touched and why (archived: the archive has its own copy,
  usp_RestoreYear uses it; noApproval: the version works without approval); 4 = totals and the token.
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
                         Skipped varchar(20) NULL, ChangedAfter bit NOT NULL DEFAULT 0);

-- Only Apply keeps others away, by locks it holds to its end: first the approvals, then the bindings. The dry run locks nothing;
-- whatever changes after it gives another token.
IF @frzMode = 'Apply'
BEGIN
    BEGIN TRANSACTION;
    DECLARE @frzHold bigint = (SELECT COUNT_BIG(*) FROM wf.ApprovalState WITH (UPDLOCK, HOLDLOCK) WHERE Status = 2 AND ApprovedBindingSetId IS NULL);
    SET @frzHold = (SELECT COUNT_BIG(*) FROM cfg.CalculationBinding WITH (HOLDLOCK) WHERE IsActive = 1);
END;

INSERT INTO @frzState (StateId, SheetDefId, ApprovedAt, Skipped)
SELECT a.Id, a.SheetDefId, a.ApprovedAt,
       CASE WHEN v.WorkflowMode <> 0 THEN 'noApproval'
            -- the archive of the month has its own copy; a document that still lives in the working tables does not use it
            WHEN EXISTS (SELECT 1 FROM arc.CalcSnapshotPeriod m WHERE m.PeriodKey = a.PeriodKey)
                 AND NOT EXISTS (SELECT 1 FROM doc.TableInstance ti JOIN cfg.TableDef t ON t.Id = ti.TableDefId
                                 WHERE ti.PeriodKey = a.PeriodKey AND ti.DocumentId = a.DocumentId AND t.SheetDefId = a.SheetDefId)
            THEN 'archived' END
FROM   wf.ApprovalState a
JOIN   cfg.SheetDef sd ON sd.Id = a.SheetDefId
JOIN   cfg.TemplateVersion v ON v.Id = sd.TemplateVersionId
WHERE  a.Status = 2 AND a.ApprovedBindingSetId IS NULL;

-- One group per sheet: today every month of a sheet follows the same live bindings.
INSERT INTO @frz (Grp, SheetDefId)
SELECT DISTINCT SheetDefId, SheetDefId FROM @frzState WHERE Skipped IS NULL;

INSERT INTO @frzItem (Grp, BindingId, TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson)
SELECT g.Grp, b.Id, b.TableDefId, b.ColumnDefId, b.MethodologyId, b.OutputCode, b.MatchJson
FROM   @frz g
JOIN   cfg.TableDef t ON t.SheetDefId = g.SheetDefId
JOIN   cfg.CalculationBinding b ON b.TableDefId = t.Id
WHERE  b.IsActive = 1;

UPDATE s
SET    s.ChangedAfter = 1
FROM   @frzState s
WHERE  s.Skipped IS NULL
  AND  EXISTS (SELECT 1
               FROM   aud.StructureChange c
               JOIN   cfg.CalculationBinding b ON b.Id = c.EntityId
               JOIN   cfg.TableDef t ON t.Id = b.TableDefId
               WHERE  c.EntityType = N'cfg.CalculationBinding' AND t.SheetDefId = s.SheetDefId AND c.ChangedAt > s.ApprovedAt);

DECLARE @frzList varchar(64) = CONVERT(varchar(64), HASHBYTES('SHA2_256', CONCAT(
    (SELECT CONCAT(StateId, N'|', SheetDefId, N'|', CONVERT(varchar(30), ApprovedAt, 126), N';') AS [text()]
     FROM   @frzState WHERE Skipped IS NULL ORDER BY StateId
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
WHERE  s.Skipped IS NULL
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

SELECT @frzMode AS Mode, DB_NAME() AS DatabaseName, COUNT(*) AS Approvals, @frzList AS Token FROM @frzState WHERE Skipped IS NULL;

IF @frzMode = 'DryRun'
    RETURN;

IF @frzToken <> @frzList
    THROW 51904, 'Freeze: the token is not the one of this list. Approvals or bindings changed since the dry run: make the list again.', 1;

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

SELECT @@ROWCOUNT AS Frozen;
COMMIT;
