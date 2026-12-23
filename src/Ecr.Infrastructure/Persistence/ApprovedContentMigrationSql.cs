// src/Ecr.Infrastructure/Persistence/ApprovedContentMigrationSql.cs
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
    /// <summary>First step of <c>Down</c>: copies that stay in the database.</summary>
    public const string KeepCopies = """
        EXEC(N'
        DROP TABLE IF EXISTS wf.KeptApprovedContent, cfg.KeptApprovedBindingSetItem, cfg.KeptApprovedBindingSet;
        SELECT CAST(Id AS int) AS Id, SheetDefId, ContentHash INTO cfg.KeptApprovedBindingSet FROM cfg.ApprovedBindingSet;
        SELECT SetId, BindingId, TableDefId, ColumnDefId, MethodologyId, OutputCode, MatchJson
        INTO   cfg.KeptApprovedBindingSetItem FROM cfg.ApprovedBindingSetItem;
        SELECT CAST(Id AS bigint) AS StateId, SheetDefId, ApprovedAt, ApprovedBindingSetId, ApprovedRowMark
        INTO   wf.KeptApprovedContent FROM wf.ApprovalState
        WHERE  ApprovedBindingSetId IS NOT NULL OR ApprovedRowMark IS NOT NULL;');
        """;

    /// <summary>
    /// Last step of <c>Up</c>: takes the copies back, then removes them. Only an approval that is still the same one (moment
    /// and sheet) gets its content back; one reopened, approved again or moved to another version meanwhile keeps
    /// <c>NULL</c> and is listed by <c>Freeze-ApprovedBindings.sql</c>.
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
        DROP TABLE wf.KeptApprovedContent, cfg.KeptApprovedBindingSetItem, cfg.KeptApprovedBindingSet;');
        """;
}
