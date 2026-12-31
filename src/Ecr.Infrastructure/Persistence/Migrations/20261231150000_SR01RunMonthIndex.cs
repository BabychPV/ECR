using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// The index that leads to the runs of one month of a document in any state (F423). The unique one with the same key holds only the current runs, so the
    /// question "has a run started since this change" read every run ever made.
    /// </summary>
    /// <remarks>
    /// No data is changed. <c>ONLINE</c> only where the edition has it (<c>EngineEdition</c> 3, 5, 8); an index that is already there stays. The way back
    /// removes the index and loses nothing.
    /// ⚠ The program of this version names the index in its questions and does not answer them without it (error 308). It does not start on a database without
    /// this migration, and an update runs the migration before the services start. The former program does not know the index.
    /// </remarks>
    public partial class SR01RunMonthIndex : Migration
    {
        /// <summary>The statement that builds the index if it is missing.</summary>
        /// <param name="engineEdition">T-SQL of type <c>int</c>; a literal in the test of an edition without <c>ONLINE</c>.</param>
        /// <returns>T-SQL; run again it changes nothing.</returns>
        public static string CreateSql(string engineEdition)
            => $"""
                IF INDEXPROPERTY(OBJECT_ID(N'calc.CalculationRun'), N'IX_CalculationRun_Month', 'IndexID') IS NULL
                BEGIN
                    DECLARE @sr01Create nvarchar(max) =
                        N'CREATE NONCLUSTERED INDEX IX_CalculationRun_Month ON calc.CalculationRun (ProjectId, PeriodKey, DocumentId) INCLUDE (Status, StartedAt)'
                        + CASE WHEN {engineEdition} IN (3, 5, 8) THEN N' WITH (ONLINE = ON);' ELSE N';' END;
                    EXEC sys.sp_executesql @sr01Create;
                END;
                """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
            => migrationBuilder.Sql(CreateSql(D450DocumentOwnerIndex.EngineEditionExpression));

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
            => migrationBuilder.Sql("DROP INDEX IF EXISTS IX_CalculationRun_Month ON calc.CalculationRun;");
    }
}