using Ecr.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Ecr.TestKit;

/// <summary>
/// F82: the columns of the limits of units, until their migration is written: two other lanes write theirs before it, and a migration
/// has one place in the chain. The model has the columns already, so nothing reads or writes a unit, a row or a version without them.
/// </summary>
/// <remarks>⛔ Goes away in the commit that adds the migration, together with its line in <see cref="EfWarningGuard"/>.</remarks>
internal static class ColumnsBeforeMigration
{
    /// <summary>Adds what the migration will add, with the names of the configurations. Nothing happens where it is there already.</summary>
    /// <param name="db">Database with all migrations.</param>
    public static async Task AddAsync(EcrDbContext db)
    {
        await db.Database.ExecuteSqlRawAsync("""
            IF COL_LENGTH(N'uom.Unit', N'MinValue') IS NULL
                ALTER TABLE uom.Unit ADD MinValue decimal(34,16) NULL, MaxValue decimal(34,16) NULL;
            IF COL_LENGTH(N'cfg.RowDef', N'UnitId') IS NULL
                ALTER TABLE cfg.RowDef ADD UnitId int NULL;
            IF COL_LENGTH(N'cfg.TemplateVersion', N'EnforcesUnitLimits') IS NULL
                ALTER TABLE cfg.TemplateVersion ADD EnforcesUnitLimits bit NOT NULL CONSTRAINT DF_TV_EnforcesUnitLimits DEFAULT (0);
            """).ConfigureAwait(false);

        // A batch of its own: a batch is compiled before it runs, and these name the columns the first one adds.
        await db.Database.ExecuteSqlRawAsync("""
            IF OBJECT_ID(N'uom.CK_Unit_Limits', N'C') IS NULL
                ALTER TABLE uom.Unit WITH CHECK ADD CONSTRAINT CK_Unit_Limits CHECK (MinValue < MaxValue);
            IF INDEXPROPERTY(OBJECT_ID(N'cfg.RowDef'), N'IX_RowDef_UnitId', N'IndexID') IS NULL
                CREATE INDEX IX_RowDef_UnitId ON cfg.RowDef (UnitId);
            IF OBJECT_ID(N'cfg.FK_RowDef_Unit', N'F') IS NULL
                ALTER TABLE cfg.RowDef WITH CHECK ADD CONSTRAINT FK_RowDef_Unit FOREIGN KEY (UnitId) REFERENCES uom.Unit (Id);
            """).ConfigureAwait(false);
    }
}
