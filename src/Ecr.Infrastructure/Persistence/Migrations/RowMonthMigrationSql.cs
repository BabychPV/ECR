namespace Ecr.Infrastructure.Persistence;

/// <summary>
/// fx-month-rows-two-numbers: data steps of the migration that adds the month of a row. Going back must not lose the months: the fill of an
/// update has its turn once and does not look at such a table again, so after the next update an approved month would no longer be the only one
/// locked.
/// </summary>
/// <remarks>
/// The layout stays as the fill has set it, also in the old build: the table is kept once a year there as well, and what is typed meanwhile is
/// seen in every month and stays where the new build reads it. Each step runs through <c>EXEC</c>: the idempotent script compiles a batch even
/// when its step is skipped, and the column does not exist at that moment.
/// </remarks>
public static class RowMonthMigrationSql
{
    /// <summary>First step of <c>Down</c>: a copy that stays in the database.</summary>
    public const string KeepMonths = """
        EXEC(N'
        DROP TABLE IF EXISTS cfg.KeptRowMonth;
        SELECT CAST(Id AS int) AS Id, MonthNumber INTO cfg.KeptRowMonth FROM cfg.RowDef WHERE MonthNumber IS NOT NULL;');
        """;

    /// <summary>Last step of <c>Up</c>: takes the copy back, then removes it.</summary>
    public const string TakeMonthsBack = """
        IF OBJECT_ID(N'cfg.KeptRowMonth', N'U') IS NOT NULL
        EXEC(N'
        UPDATE r
        SET    r.MonthNumber = k.MonthNumber
        FROM   cfg.RowDef r
        JOIN   cfg.KeptRowMonth k ON k.Id = r.Id;
        DROP TABLE cfg.KeptRowMonth;');
        """;
}
