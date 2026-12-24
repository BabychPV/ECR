-- tools/e2e/waiting-value.sql
-- fx-held-back-values: a number of a source that an approved month holds back (ext.WaitingCellValue), as a run of the source records it, for
-- src/Ecr.Web/e2e/waitingValues.spec.ts. Another number replaces the line, as in the product; that a decision stays with the same number is
-- the matter of the server tests.
--
-- ⛔ Only the stand's TEMPORARY database (tools/e2e-stand.ps1): only a collection writes these lines, and the stand talks to no source; the
-- product has no test endpoints.
-- ⚠ Guard: without the Ecr_E2E_Temp mark on the database the script stops — it does not touch another database.
--
-- sqlcmd variables: $(DocumentId), $(TableInstanceId), $(PeriodKey), $(SheetDefId), $(BlockingPeriod), $(Shared) (true or false) and
-- $(Value) are numbers from the scenario's API; $(RowKey) and $(ColumnCode) are codes the scenario has made.
SET NOCOUNT ON;
SET QUOTED_IDENTIFIER ON;
SET ANSI_NULLS ON;
SET XACT_ABORT ON;

IF NOT EXISTS (SELECT 1 FROM sys.extended_properties WHERE class = 0 AND name = N'Ecr_E2E_Temp')
    THROW 50604, 'waiting-value: the database is not an e2e stand database (no Ecr_E2E_Temp mark)', 1;

DECLARE @table int, @column int, @now datetime2(3) = SYSUTCDATETIME();
SELECT @table = i.TableDefId, @column = c.Id
  FROM doc.TableInstance AS i
  JOIN cfg.ColumnDef AS c ON c.TableDefId = i.TableDefId AND c.Code = N'$(ColumnCode)'
 WHERE i.PeriodKey = $(PeriodKey) AND i.Id = $(TableInstanceId) AND i.DocumentId = $(DocumentId);
IF @column IS NULL
    THROW 50604, 'waiting-value: no such table or column in the document', 1;

DECLARE @blockers nvarchar(max) = N'[{"sheetDefId":$(SheetDefId),"copyId":null,"periods":[$(BlockingPeriod)],"shared":$(Shared)}]';
BEGIN TRANSACTION;
DELETE FROM ext.WaitingCellValue
 WHERE PeriodKey = $(PeriodKey) AND TableInstanceId = $(TableInstanceId) AND RowKey = N'$(RowKey)' AND ColumnDefId = @column AND Origin = 1;

-- Origin 1: collected; Reason 1: the month is approved.
INSERT INTO ext.WaitingCellValue (PeriodKey, TableInstanceId, RowKey, ColumnDefId, Origin, DocumentId, TableDefId, Value, Reason, BlockersJson,
                                  BlockersHash, SourceEntityId, MapId, Since, LastSeenAt)
VALUES ($(PeriodKey), $(TableInstanceId), N'$(RowKey)', @column, 1, $(DocumentId), @table, N'$(Value)', 1,
        @blockers, CAST(HASHBYTES('SHA2_256', @blockers) AS binary(32)), NULL, NULL, @now, @now);
INSERT INTO ext.WaitingBlockerMonth (BlockersHash, SheetDefId, CopyKey, PeriodKey)
SELECT CAST(HASHBYTES('SHA2_256', @blockers) AS binary(32)), $(SheetDefId), 0, $(BlockingPeriod)
 WHERE NOT EXISTS (SELECT 1 FROM ext.WaitingBlockerMonth WHERE BlockersHash = CAST(HASHBYTES('SHA2_256', @blockers) AS binary(32)));
COMMIT;

SELECT CONCAT('waiting document=', DocumentId, ' period=', PeriodKey, ' value=', Value)
  FROM ext.WaitingCellValue
 WHERE DocumentId = $(DocumentId);
