namespace Ecr.TestKit;

/// <summary>
/// Structure of a published version changed by a test on purpose: the triggers of <c>10-triggers.sql</c> refuse it, so the version is a
/// draft for the length of the command. A draft stays as it is.
/// </summary>
public static class FrozenStructure
{
    /// <summary>SQL that marks columns as removed, whatever the state of their version.</summary>
    /// <param name="where">Condition on <c>cfg.ColumnDef</c>, without an alias; test values only.</param>
    public static string RemoveColumns(string where) => $"""
        SET XACT_ABORT ON;
        BEGIN TRANSACTION;
        DECLARE @frozen TABLE (Id int PRIMARY KEY, Status tinyint NOT NULL);
        INSERT INTO @frozen (Id, Status)
        SELECT DISTINCT v.Id, v.Status
          FROM (SELECT TableDefId FROM cfg.ColumnDef WHERE {where}) AS c
          JOIN cfg.TableDef AS t ON t.Id = c.TableDefId
          JOIN cfg.SheetDef AS s ON s.Id = t.SheetDefId
          JOIN cfg.TemplateVersion AS v ON v.Id = s.TemplateVersionId
         WHERE v.Status IN (1, 2);
        UPDATE v SET Status = 0 FROM cfg.TemplateVersion AS v JOIN @frozen AS f ON f.Id = v.Id;
        UPDATE cfg.ColumnDef SET IsDeleted = 1, DeletedAt = SYSUTCDATETIME() WHERE {where};
        UPDATE v SET Status = f.Status FROM cfg.TemplateVersion AS v JOIN @frozen AS f ON f.Id = v.Id;
        COMMIT;
        """;
}
