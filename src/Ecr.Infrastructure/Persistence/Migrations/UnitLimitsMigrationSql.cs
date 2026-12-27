namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// F82: data steps of the migration that adds the limits of units. Going back must not lose what people have set: the limits of every unit
/// (also the ones taken away, else the update would give the standard ones again), the units of rows, and the versions that refuse.
/// </summary>
/// <remarks>Each step runs through <c>EXEC</c>: the idempotent script compiles a batch even when its step is skipped, and the columns do not
/// exist at that moment.</remarks>
public static class UnitLimitsMigrationSql
{
    /// <summary>First step of <c>Down</c>: copies that stay in the database.</summary>
    public const string Keep = """
        EXEC(N'
        DROP TABLE IF EXISTS cfg.KeptUnitLimit;
        DROP TABLE IF EXISTS cfg.KeptRowUnit;
        DROP TABLE IF EXISTS cfg.KeptUnitLimitVersion;
        SELECT CAST(Id AS int) AS Id, MinValue, MaxValue INTO cfg.KeptUnitLimit FROM uom.Unit;
        SELECT CAST(Id AS int) AS Id, UnitId INTO cfg.KeptRowUnit FROM cfg.RowDef WHERE UnitId IS NOT NULL;
        SELECT CAST(Id AS int) AS Id INTO cfg.KeptUnitLimitVersion FROM cfg.TemplateVersion WHERE EnforcesUnitLimits = 1;');
        """;

    /// <summary>Step of <c>Up</c> after the standard limits: takes the copies back, then removes them.</summary>
    /// <remarks>
    /// The guard of published rows is off for its own statement: it takes the returned unit for a change of the structure when it is still the
    /// one of the new build. A row or a unit deleted meanwhile is left out. An error ends the whole step (<c>XACT_ABORT</c>): a runner that goes
    /// on after the failed statement would drop the only copy.
    /// </remarks>
    public const string TakeBack = """
        IF OBJECT_ID(N'cfg.KeptUnitLimitVersion', N'U') IS NOT NULL
        EXEC(N'
        SET XACT_ABORT ON;
        UPDATE u
        SET    u.MinValue = k.MinValue, u.MaxValue = k.MaxValue
        FROM   uom.Unit u
        JOIN   cfg.KeptUnitLimit k ON k.Id = u.Id;
        UPDATE v
        SET    v.EnforcesUnitLimits = 1
        FROM   cfg.TemplateVersion v
        JOIN   cfg.KeptUnitLimitVersion k ON k.Id = v.Id;
        IF OBJECT_ID(N''cfg.TR_RowDef_Immutable'', N''TR'') IS NOT NULL
            ALTER TABLE cfg.RowDef DISABLE TRIGGER TR_RowDef_Immutable;
        UPDATE r
        SET    r.UnitId = k.UnitId
        FROM   cfg.RowDef r
        JOIN   cfg.KeptRowUnit k ON k.Id = r.Id
        JOIN   uom.Unit u ON u.Id = k.UnitId;
        IF OBJECT_ID(N''cfg.TR_RowDef_Immutable'', N''TR'') IS NOT NULL
            ALTER TABLE cfg.RowDef ENABLE TRIGGER TR_RowDef_Immutable;
        DROP TABLE cfg.KeptUnitLimit;
        DROP TABLE cfg.KeptRowUnit;
        DROP TABLE cfg.KeptUnitLimitVersion;');
        """;
}
