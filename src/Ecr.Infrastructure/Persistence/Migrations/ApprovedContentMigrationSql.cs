// src/Ecr.Infrastructure/Persistence/Migrations/ApprovedContentMigrationSql.cs
namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// R4: data steps of the migration that adds the content of an approval. Going back must not lose it: earlier bindings are
/// stored nowhere else, and a second update would freeze the bindings of that day, so an approved month would change
/// without a trace.
/// </summary>
/// <remarks>
/// Each step runs through <c>EXEC</c>: the idempotent script compiles a batch even when its step is skipped, and the columns
/// do not exist at that moment.
/// </remarks>
public static class ApprovedContentMigrationSql
{
    /// <summary>
    /// First step of <c>Down</c>: copies that stay in the database. Rows hidden in approved months are shown again: the old build
    /// knows nothing about them, and a reopened month would miss them.
    /// </summary>
    public const string KeepCopies = """
        EXEC(N'
        DROP TABLE IF EXISTS wf.KeptApprovedHiddenRow, wf.KeptApprovedContent, cfg.KeptApprovedBindingSetItem, cfg.KeptApprovedBindingSet;
        SELECT CAST(Id AS int) AS Id, SheetDefId, ContentHash INTO cfg.KeptApprovedBindingSet FROM cfg.ApprovedBindingSet;
        SELECT SetId, BindingId, TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson
        INTO   cfg.KeptApprovedBindingSetItem FROM cfg.ApprovedBindingSetItem;
        SELECT CAST(Id AS bigint) AS StateId, SheetDefId, ApprovedAt, ApprovedBindingSetId, ApprovedRowMark
        INTO   wf.KeptApprovedContent FROM wf.ApprovalState
        WHERE  ApprovedBindingSetId IS NOT NULL OR ApprovedRowMark IS NOT NULL;
        SELECT ApprovalStateId, TableRowId INTO wf.KeptApprovedHiddenRow FROM wf.ApprovedHiddenRow;
        UPDATE r
        SET    r.IsDeleted = 0
        FROM   doc.TableRow r
        JOIN   wf.ApprovalState a     ON a.PeriodKey = r.PeriodKey
        JOIN   wf.ApprovedHiddenRow h ON h.ApprovalStateId = a.Id AND h.TableRowId = r.Id;');
        """;

    /// <summary>
    /// Last step of <c>Up</c>: takes the copies back, then removes them. Only an approval that is still the same one (moment
    /// and sheet) gets its content back; one reopened, approved again or moved to another version meanwhile keeps
    /// <c>NULL</c> and is listed by <c>Freeze-ApprovedBindings.sql</c>. The same for its hidden rows: hidden again only for an
    /// approval that is still the same, and never a row that has an entered value by now. A row that went to the archive meanwhile is
    /// still hidden there; only the record of it comes back.
    /// </summary>
    public const string TakeCopiesBack = """
        IF OBJECT_ID(N'wf.KeptApprovedContent', N'U') IS NOT NULL
        EXEC(N'
        SET IDENTITY_INSERT cfg.ApprovedBindingSet ON;
        INSERT INTO cfg.ApprovedBindingSet (Id, SheetDefId, ContentHash)
        SELECT Id, SheetDefId, ContentHash FROM cfg.KeptApprovedBindingSet;
        SET IDENTITY_INSERT cfg.ApprovedBindingSet OFF;
        INSERT INTO cfg.ApprovedBindingSetItem (SetId, BindingId, TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson)
        SELECT SetId, BindingId, TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson FROM cfg.KeptApprovedBindingSetItem;
        UPDATE a
        SET    a.ApprovedBindingSetId = k.ApprovedBindingSetId, a.ApprovedRowMark = k.ApprovedRowMark
        FROM   wf.ApprovalState a
        JOIN   wf.KeptApprovedContent k ON k.StateId = a.Id AND k.SheetDefId = a.SheetDefId
               AND EXISTS (SELECT k.ApprovedAt INTERSECT SELECT a.ApprovedAt)
        WHERE  a.Status = 2;
        INSERT INTO wf.ApprovedHiddenRow (ApprovalStateId, TableRowId)
        SELECT h.ApprovalStateId, h.TableRowId
        FROM   wf.KeptApprovedHiddenRow h
        JOIN   wf.KeptApprovedContent k ON k.StateId = h.ApprovalStateId
        JOIN   wf.ApprovalState a ON a.Id = k.StateId AND a.SheetDefId = k.SheetDefId AND a.Status = 2
               AND EXISTS (SELECT k.ApprovedAt INTERSECT SELECT a.ApprovedAt)
        JOIN   doc.TableRow r ON r.PeriodKey = a.PeriodKey AND r.Id = h.TableRowId AND r.IsDeleted = 0
        WHERE  NOT EXISTS (SELECT 1 FROM doc.CellValue c
                           WHERE c.PeriodKey = r.PeriodKey AND c.TableRowId = r.Id AND c.IsEmpty = 0 AND c.IsCalculated = 0);
        UPDATE r
        SET    r.IsDeleted = 1
        FROM   doc.TableRow r
        JOIN   wf.ApprovalState a     ON a.PeriodKey = r.PeriodKey
        JOIN   wf.ApprovedHiddenRow h ON h.ApprovalStateId = a.Id AND h.TableRowId = r.Id;');
        IF OBJECT_ID(N'wf.KeptApprovedHiddenRow', N'U') IS NOT NULL AND OBJECT_ID(N'arc.TableRow', N'U') IS NOT NULL
        EXEC(N'
        INSERT INTO wf.ApprovedHiddenRow (ApprovalStateId, TableRowId)
        SELECT h.ApprovalStateId, h.TableRowId
        FROM   wf.KeptApprovedHiddenRow h
        JOIN   wf.KeptApprovedContent k ON k.StateId = h.ApprovalStateId
        JOIN   wf.ApprovalState a ON a.Id = k.StateId AND a.SheetDefId = k.SheetDefId AND a.Status = 2
               AND EXISTS (SELECT k.ApprovedAt INTERSECT SELECT a.ApprovedAt)
        JOIN   arc.TableRow r ON r.PeriodKey = a.PeriodKey AND r.Id = h.TableRowId AND r.IsDeleted = 1
        WHERE  NOT EXISTS (SELECT 1 FROM doc.TableRow hot WHERE hot.PeriodKey = r.PeriodKey AND hot.Id = r.Id);');
        IF OBJECT_ID(N'wf.KeptApprovedContent', N'U') IS NOT NULL
        EXEC(N'
        DROP TABLE wf.KeptApprovedHiddenRow, wf.KeptApprovedContent, cfg.KeptApprovedBindingSetItem, cfg.KeptApprovedBindingSet;');
        """;
}
