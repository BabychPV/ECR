namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// F200: data steps of the migration that lets a part name the result it divides. Going back must not lose a division: in an approved month nobody can
/// make it again, so the month would come back changed.
/// </summary>
/// <remarks>Each step runs through <c>EXEC</c>: the idempotent script compiles a batch even when its step is skipped, and the columns do not exist at that
/// moment.</remarks>
public static class CellPermitPartResultMigrationSql
{
    /// <summary>First step of <c>Down</c>: the parts of results go to a table that stays in the database, and how many there are is printed.</summary>
    /// <remarks>
    /// Those of the archive stay in it and are written down as well (<c>InArchive</c>): the older version knows nothing of the names, so it gives a year back
    /// without them.
    /// </remarks>
    public const string Keep = """
        EXEC(N'
        SET XACT_ABORT ON;
        DROP TABLE IF EXISTS doc.KeptResultPart;
        SELECT CAST(0 AS bit) AS InArchive, PeriodKey, DocumentId, TableDefId, SheetCopyId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom, DayTo,
               ValueNumeric, MethodologyId, OutputCode, SubstanceEntryId
        INTO   doc.KeptResultPart FROM doc.CellPermitPart WHERE MethodologyId IS NOT NULL;
        DELETE FROM doc.CellPermitPart WHERE MethodologyId IS NOT NULL;');
        IF COL_LENGTH(N'arc.CellPermitPart', N'MethodologyId') IS NOT NULL
        EXEC(N'
        INSERT INTO doc.KeptResultPart (InArchive, PeriodKey, DocumentId, TableDefId, SheetCopyId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom,
                                        DayTo, ValueNumeric, MethodologyId, OutputCode, SubstanceEntryId)
        SELECT 1, PeriodKey, DocumentId, TableDefId, SheetCopyId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom, DayTo, ValueNumeric, MethodologyId,
               OutputCode, SubstanceEntryId
        FROM   arc.CellPermitPart WHERE MethodologyId IS NOT NULL;');
        EXEC(N'
        DECLARE @pp01Line nvarchar(400) = (SELECT CONCAT(N''PP01: parts of numbers of methodologies, kept in doc.KeptResultPart for the next update: '',
                                                         COUNT(*), N'', documents: '', COUNT(DISTINCT DocumentId),
                                                         N'', parts in the archive: '', COUNT(CASE WHEN InArchive = 1 THEN 1 END)) FROM doc.KeptResultPart);
        PRINT @pp01Line;');
        """;

    /// <summary>Last step of <c>Up</c>: gives the parts back, then removes the table.</summary>
    /// <remarks>
    /// A part the older version brought back from the archive gets its names again, also when it was archived once more. The others are put back unless the
    /// document, the permit or the sheet was deleted meanwhile, or the cell has parts by now. An error ends the whole step (<c>XACT_ABORT</c>), so the only
    /// copy is never removed before the parts are back.
    /// </remarks>
    public const string TakeBack = """
        IF OBJECT_ID(N'doc.KeptResultPart', N'U') IS NOT NULL AND COL_LENGTH(N'arc.CellPermitPart', N'MethodologyId') IS NOT NULL
        EXEC(N'
        SET XACT_ABORT ON;
        UPDATE p
        SET    p.MethodologyId = k.MethodologyId, p.OutputCode = k.OutputCode, p.SubstanceEntryId = k.SubstanceEntryId
        FROM   arc.CellPermitPart p
        JOIN   doc.KeptResultPart k ON k.InArchive = 1 AND k.PeriodKey = p.PeriodKey AND k.DocumentId = p.DocumentId AND k.TableDefId = p.TableDefId
               AND k.RowKey = p.RowKey AND k.ColumnDefId = p.ColumnDefId AND k.PartNo = p.PartNo
               AND EXISTS (SELECT k.SheetCopyId, k.RegistryEntryId, k.DayFrom, k.DayTo, k.ValueNumeric
                           INTERSECT SELECT p.SheetCopyId, p.RegistryEntryId, p.DayFrom, p.DayTo, p.ValueNumeric)
        WHERE  p.MethodologyId IS NULL;');
        IF OBJECT_ID(N'doc.KeptResultPart', N'U') IS NOT NULL
        EXEC(N'
        SET XACT_ABORT ON;
        UPDATE p
        SET    p.MethodologyId = k.MethodologyId, p.OutputCode = k.OutputCode, p.SubstanceEntryId = k.SubstanceEntryId
        FROM   doc.CellPermitPart p
        JOIN   doc.KeptResultPart k ON k.InArchive = 1 AND k.PeriodKey = p.PeriodKey AND k.DocumentId = p.DocumentId AND k.TableDefId = p.TableDefId
               AND k.RowKey = p.RowKey AND k.ColumnDefId = p.ColumnDefId AND k.PartNo = p.PartNo
               AND EXISTS (SELECT k.SheetCopyId, k.RegistryEntryId, k.DayFrom, k.DayTo, k.ValueNumeric
                           INTERSECT SELECT p.SheetCopyId, p.RegistryEntryId, p.DayFrom, p.DayTo, p.ValueNumeric)
        WHERE  p.MethodologyId IS NULL;
        INSERT INTO doc.CellPermitPart (PeriodKey, DocumentId, TableDefId, SheetCopyId, RowKey, ColumnDefId, PartNo, RegistryEntryId, DayFrom, DayTo,
                                        ValueNumeric, MethodologyId, OutputCode, SubstanceEntryId)
        SELECT k.PeriodKey, k.DocumentId, k.TableDefId, k.SheetCopyId, k.RowKey, k.ColumnDefId, k.PartNo, k.RegistryEntryId, k.DayFrom, k.DayTo,
               k.ValueNumeric, k.MethodologyId, k.OutputCode, k.SubstanceEntryId
        FROM   doc.KeptResultPart k
        JOIN   doc.Document d ON d.Id = k.DocumentId
        JOIN   cfg.TableDef t ON t.Id = k.TableDefId
        JOIN   dic.RegistryEntry e ON e.Id = k.RegistryEntryId
        WHERE  k.InArchive = 0
          AND (k.SheetCopyId IS NULL OR EXISTS (SELECT 1 FROM doc.DocumentSheet s WHERE s.Id = k.SheetCopyId))
          AND NOT EXISTS (SELECT 1 FROM doc.CellPermitPart p
                           WHERE p.PeriodKey = k.PeriodKey AND p.DocumentId = k.DocumentId AND p.TableDefId = k.TableDefId AND p.RowKey = k.RowKey
                             AND p.ColumnDefId = k.ColumnDefId AND EXISTS (SELECT p.SheetCopyId INTERSECT SELECT k.SheetCopyId));
        DROP TABLE doc.KeptResultPart;');
        """;
}
