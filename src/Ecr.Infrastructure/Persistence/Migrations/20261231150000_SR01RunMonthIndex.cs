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
    /// The program names the index nowhere: without it the answers are the same, but take many times longer (16 s of CPU in place of 0.7 s with 44,500 runs and 800 marks).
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