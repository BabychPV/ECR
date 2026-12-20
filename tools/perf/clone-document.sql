/*
  tools/perf/clone-document.sql — load harness for template batch recalculation (integ-recalc-template-batch, AC-P).

  Clones ONE document N times inside its own project (synthetic copies for performance measurements):
  doc.Document, doc.DocumentSheet (copy links remapped), doc.DocumentHeaderValue, doc.DocumentIndexValue,
  doc.TableInstance, doc.TableRow (ids from their sequences), doc.CellValue, doc.CellStyle, doc.CellFormulaOverride.
  Not copied: calculation results/runs (the first recalculation produces them), workflow states (clones are drafts:
  nothing approved — the worst case for a mass recalculation), audit, discussions, permits, source links.

  ⛔ Refuses to run outside a scratch database (name must start with EcrScratch_). Never point it at live databases.

  Usage (any document id, any N):
    sqlcmd -S localhost -E -d EcrScratch_tb -b -I -f 65001 -i tools\perf\clone-document.sql ^
           -v SourceDocumentId=96 Count=200 Tag=TB
  Clones get BusinessKey '<source key>-<Tag><nnnn>'; re-running with the same Tag fails on UQ_Document (by design).
*/
SET NOCOUNT ON;
SET XACT_ABORT ON;

IF DB_NAME() NOT LIKE N'EcrScratch[_]%'
BEGIN
    RAISERROR(N'clone-document.sql runs only on a scratch database (EcrScratch_*), not on %s.', 16, 1, N'this database');
    RETURN;
END;

DECLARE @Source bigint = $(SourceDocumentId);
DECLARE @Count int = $(Count);
DECLARE @Tag nvarchar(16) = N'$(Tag)';

IF NOT EXISTS (SELECT 1 FROM doc.Document WHERE Id = @Source)
BEGIN
    RAISERROR(N'Source document %I64d does not exist.', 16, 1, @Source);
    RETURN;
END;

-- Data this harness does not clone: say so instead of producing silently different copies.
DECLARE @skipped nvarchar(400) = CONCAT_WS(N', ',
    IIF(EXISTS (SELECT 1 FROM doc.CellPermitPart WHERE DocumentId = @Source), N'CellPermitPart', NULL),
    IIF(EXISTS (SELECT 1 FROM doc.PermitSegment WHERE DocumentId = @Source), N'PermitSegment', NULL),
    IIF(EXISTS (SELECT 1 FROM ext.SourceEventMap WHERE DocumentId = @Source), N'SourceEventMap', NULL),
    IIF(EXISTS (SELECT 1 FROM ext.CellSourceValue c JOIN doc.TableInstance i ON i.Id = c.TableInstanceId WHERE i.DocumentId = @Source), N'CellSourceValue', NULL));
IF @skipped <> N''
    PRINT CONCAT(N'WARNING: not cloned (source has rows): ', @skipped);

BEGIN TRANSACTION;

-- 1. Documents.
DECLARE @docs TABLE (N int PRIMARY KEY, NewId bigint NOT NULL UNIQUE);
DECLARE @numbers TABLE (N int PRIMARY KEY);
INSERT @numbers (N) SELECT TOP (@Count) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) FROM sys.all_objects a CROSS JOIN sys.all_objects b;

MERGE doc.Document AS t
USING (SELECT n.N, d.ProjectId, d.BusinessKey, d.NameL10n, d.CreatedAt, d.CreatedByUserId, d.ModifiedAt, d.ModifiedByUserId, d.TemplateId
       FROM @numbers n CROSS JOIN doc.Document d WHERE d.Id = @Source) AS s
ON 1 = 0
WHEN NOT MATCHED THEN
    INSERT (ProjectId, BusinessKey, NameL10n, CreatedAt, CreatedByUserId, ModifiedAt, ModifiedByUserId, TemplateId)
    VALUES (s.ProjectId, CONCAT(s.BusinessKey, N'-', @Tag, RIGHT(CONCAT(N'0000', s.N), 4)), s.NameL10n, s.CreatedAt,
            s.CreatedByUserId, s.ModifiedAt, s.ModifiedByUserId, s.TemplateId)
OUTPUT s.N, inserted.Id INTO @docs (N, NewId);

-- 2. Sheets (copy links remapped in a second pass).
DECLARE @sheets TABLE (OldId bigint NOT NULL, NewDoc bigint NOT NULL, NewId bigint NOT NULL, PRIMARY KEY (NewDoc, OldId));
MERGE doc.DocumentSheet AS t
USING (SELECT d.NewId AS NewDoc, s.Id AS OldId, s.SheetDefId, s.IsIncluded, s.CopyOrdinal, s.NameOverrideL10n
       FROM @docs d CROSS JOIN doc.DocumentSheet s WHERE s.DocumentId = @Source) AS s
ON 1 = 0
WHEN NOT MATCHED THEN
    INSERT (DocumentId, SheetDefId, IsIncluded, CopyOfId, CopyOrdinal, NameOverrideL10n)
    VALUES (s.NewDoc, s.SheetDefId, s.IsIncluded, NULL, s.CopyOrdinal, s.NameOverrideL10n)
OUTPUT s.OldId, s.NewDoc, inserted.Id INTO @sheets (OldId, NewDoc, NewId);

UPDATE ns SET CopyOfId = m2.NewId
FROM doc.DocumentSheet ns
JOIN @sheets m ON m.NewId = ns.Id
JOIN doc.DocumentSheet os ON os.Id = m.OldId
JOIN @sheets m2 ON m2.NewDoc = m.NewDoc AND m2.OldId = os.CopyOfId
WHERE os.CopyOfId IS NOT NULL;

-- 3. Header and index values.
INSERT doc.DocumentHeaderValue (DocumentId, HeaderFieldDefId, ValueString, ValueNumeric, ValueDate, ValueBool, ValueRegistryEntryId, ValueUnitId, IsEmpty)
SELECT d.NewId, h.HeaderFieldDefId, h.ValueString, h.ValueNumeric, h.ValueDate, h.ValueBool, h.ValueRegistryEntryId, h.ValueUnitId, h.IsEmpty
FROM @docs d CROSS JOIN doc.DocumentHeaderValue h WHERE h.DocumentId = @Source;

INSERT doc.DocumentIndexValue (DocumentId, ColumnDefId, ValueString, ValueNumeric, ValueDate)
SELECT d.NewId, v.ColumnDefId, v.ValueString, v.ValueNumeric, v.ValueDate
FROM @docs d CROSS JOIN doc.DocumentIndexValue v WHERE v.DocumentId = @Source;

-- 4. Table instances: ids from doc.TableInstanceSeq, one range for all clones.
CREATE TABLE #inst (NewDoc bigint NOT NULL, OldId bigint NOT NULL, NewId bigint NOT NULL, PeriodKey int NOT NULL, PRIMARY KEY (NewDoc, OldId));
DECLARE @instances int = (SELECT COUNT(*) FROM doc.TableInstance WHERE DocumentId = @Source) * @Count;
DECLARE @first sql_variant;
IF @instances > 0
BEGIN
    EXEC sys.sp_sequence_get_range @sequence_name = N'doc.TableInstanceSeq', @range_size = @instances, @range_first_value = @first OUTPUT;
    INSERT #inst (NewDoc, OldId, NewId, PeriodKey)
    SELECT d.NewId, i.Id, CAST(@first AS bigint) + ROW_NUMBER() OVER (ORDER BY d.NewId, i.Id) - 1, i.PeriodKey
    FROM @docs d CROSS JOIN doc.TableInstance i WHERE i.DocumentId = @Source;

    INSERT doc.TableInstance (PeriodKey, Id, DocumentId, TableDefId, CreatedAt, ModifiedAt, SheetCopyId)
    SELECT i.PeriodKey, m.NewId, m.NewDoc, i.TableDefId, i.CreatedAt, i.ModifiedAt, sc.NewId
    FROM #inst m
    JOIN doc.TableInstance i ON i.Id = m.OldId AND i.PeriodKey = m.PeriodKey
    LEFT JOIN @sheets sc ON sc.NewDoc = m.NewDoc AND sc.OldId = i.SheetCopyId;
END;

-- 5. Rows: ids from doc.TableRowSeq.
CREATE TABLE #row (NewInst bigint NOT NULL, OldId bigint NOT NULL, NewId bigint NOT NULL, PeriodKey int NOT NULL, PRIMARY KEY (OldId, NewInst));
DECLARE @rows int = (SELECT COUNT(*) FROM doc.TableRow r JOIN #inst m ON m.OldId = r.TableInstanceId AND m.PeriodKey = r.PeriodKey);
IF @rows > 0
BEGIN
    EXEC sys.sp_sequence_get_range @sequence_name = N'doc.TableRowSeq', @range_size = @rows, @range_first_value = @first OUTPUT;
    INSERT #row (NewInst, OldId, NewId, PeriodKey)
    SELECT m.NewId, r.Id, CAST(@first AS bigint) + ROW_NUMBER() OVER (ORDER BY m.NewId, r.Id) - 1, r.PeriodKey
    FROM #inst m JOIN doc.TableRow r ON r.TableInstanceId = m.OldId AND r.PeriodKey = m.PeriodKey;

    INSERT doc.TableRow (PeriodKey, Id, TableInstanceId, RowKey, RowDefId, Ordinal, IsDeleted, IsOrphaned, OrphanedAt, ModifiedAt)
    SELECT r.PeriodKey, m.NewId, m.NewInst, r.RowKey, r.RowDefId, r.Ordinal, r.IsDeleted, r.IsOrphaned, r.OrphanedAt, r.ModifiedAt
    FROM #row m JOIN doc.TableRow r ON r.Id = m.OldId AND r.PeriodKey = m.PeriodKey;
END;

-- 6. Cells, styles, formula overrides.
INSERT doc.CellValue (PeriodKey, TableRowId, ColumnDefId, TableDefId, ValueString, ValueNumeric, ValueDate, ValueBool, ValueRegistryEntryId, ValueUnitId, IsCalculated, IsEmpty)
SELECT v.PeriodKey, m.NewId, v.ColumnDefId, v.TableDefId, v.ValueString, v.ValueNumeric, v.ValueDate, v.ValueBool, v.ValueRegistryEntryId, v.ValueUnitId, v.IsCalculated, v.IsEmpty
FROM #row m JOIN doc.CellValue v ON v.TableRowId = m.OldId AND v.PeriodKey = m.PeriodKey;

INSERT doc.CellStyle (PeriodKey, TableRowId, ColumnDefId, BackgroundHex, ForegroundHex, IsBold, UpdatedAt, UpdatedByUserId)
SELECT s.PeriodKey, m.NewId, s.ColumnDefId, s.BackgroundHex, s.ForegroundHex, s.IsBold, s.UpdatedAt, s.UpdatedByUserId
FROM #row m JOIN doc.CellStyle s ON s.TableRowId = m.OldId AND s.PeriodKey = m.PeriodKey;

IF EXISTS (SELECT 1 FROM doc.CellFormulaOverride o JOIN #inst m ON m.OldId = o.TableInstanceId)
    PRINT N'WARNING: CellFormulaOverride rows exist on the source and are not cloned.';

COMMIT TRANSACTION;

SELECT COUNT(*) AS Clones, MIN(NewId) AS FirstDocumentId, MAX(NewId) AS LastDocumentId,
       @instances AS TableInstances, @rows AS TableRows
FROM @docs;
