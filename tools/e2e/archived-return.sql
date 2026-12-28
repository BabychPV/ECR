-- tools/e2e/archived-return.sql
-- A project in the archive whose last return gave up after its year was in the working tables again, so that the next return runs
-- as a job; for src/Ecr.Web/e2e/archiveReturnStop.spec.ts. The archive itself needs a night and closed periods, which a stand does not have.
--
-- $(Step):
--   archive  puts the project into the archive and writes the return that gave up;
--   hold     keeps the row of the project locked until `release`, a minute at the most: the job waits for it, as behind another writer;
--   held     fails with error 1222 while the row is locked;
--   release  ends `hold`;
--   forget   removes the return that gave up.
--
-- ⛔ Only the stand's TEMPORARY database (tools/e2e-stand.ps1). Without the Ecr_E2E_Temp mark on the database the script stops.
-- sqlcmd variables: $(Step) - a word above; $(ProjectId) - a number from the API of the scenario.
SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET XACT_ABORT ON;

IF NOT EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 0 AND name = N'Ecr_E2E_Temp')
    THROW 50605, 'archived-return: the database is not an e2e stand database (no Ecr_E2E_Temp mark)', 1;

DECLARE @step nvarchar(20) = N'$(Step)', @project int = $(ProjectId);

IF @step = N'archive'
BEGIN
    BEGIN TRANSACTION;
    UPDATE doc.Project SET Status = 4 /* Archived */, ClosedAt = SYSUTCDATETIME() WHERE Id = @project;
    INSERT INTO itg.ArchiveTransferRequest (Year, Direction, ProjectId, RequestedBy, Reason, Status, CreatedAt, Attempts, Error)
    SELECT YEAR(p.PeriodEnd), N'Restore', p.Id, u.Id, N'e2e: hold', N'Failed', SYSUTCDATETIME(), 3, N'TimeoutException'
      FROM doc.Project AS p CROSS JOIN (SELECT MIN(Id) AS Id FROM sec.[User]) AS u
     WHERE p.Id = @project;
    IF @@ROWCOUNT <> 1 THROW 50605, 'archived-return: no such project', 1;
    COMMIT;
END;

IF @step = N'hold'
BEGIN
    DECLARE @turns int = 0;
    BEGIN TRANSACTION;
    SELECT Id FROM doc.Project WITH (UPDLOCK, HOLDLOCK, ROWLOCK) WHERE Id = @project;
    WHILE @turns < 240 AND EXISTS (SELECT 1 FROM itg.ArchiveTransferRequest WHERE ProjectId = @project AND Reason = N'e2e: hold')
    BEGIN
        WAITFOR DELAY '00:00:00.250';
        SET @turns += 1;
    END;
    ROLLBACK;
END;

IF @step = N'held'
BEGIN
    SET LOCK_TIMEOUT 0;
    SELECT Id FROM doc.Project WITH (UPDLOCK, ROWLOCK) WHERE Id = @project;
END;

IF @step = N'release'
    UPDATE itg.ArchiveTransferRequest SET Reason = N'e2e: released' WHERE ProjectId = @project;

IF @step = N'forget'
    DELETE FROM itg.ArchiveTransferRequest WHERE ProjectId = @project;
