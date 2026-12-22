using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// integ-source-doc-reader-generic: two behaviour assumptions of the source document reader become template data -
    /// <c>cfg.RowDef.CalculationTarget</c> (the short formula target of a calculated row; before, the code cut the key at its first
    /// <c>_</c>) and <c>cfg.TableDef.ZeroInputMonthGivesZeroResults</c> (before, every source table turned an all-zero input month
    /// into zero calculated results). The backfill moves today's rules into the data ONCE, from the data shape only (no template,
    /// table or row codes), so results stay identical.
    /// </summary>
    /// <remarks>
    /// Shape rules: a calculated row (<c>CalculationRole &lt;&gt; 0</c>) whose key has an inner <c>_</c> gets the key after it as its
    /// target; a table with a month column (<c>IsMonthColumn</c> + <c>MonthNumber</c>, the superset of what a source read can read)
    /// gets the zero-month rule. All versions are updated (the new columns are not frozen by <c>TR_RowDef_Immutable</c>); a second
    /// run changes nothing. EXEC - the idempotent script compiles the batch before the columns exist
    /// (<see cref="NH01ExportNamesData.Deferred"/>).
    /// </remarks>
    public partial class SD01_SourceReaderConfig : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<bool>(
                name: "ZeroInputMonthGivesZeroResults",
                schema: "cfg",
                table: "TableDef",
                type: "bit",
                nullable: false,
                defaultValue: false)
                .Annotation("Relational:DefaultConstraintName", "DF_TableDef_ZeroMonth");

            migrationBuilder.AddColumn<string>(
                name: "CalculationTarget",
                schema: "cfg",
                table: "RowDef",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.Sql(NH01ExportNamesData.Deferred(BackfillSql));
        }

        /// <summary>One-time move of the former code rules into the data (see the class summary).</summary>
        internal const string BackfillSql = """
            UPDATE r
               SET r.CalculationTarget = SUBSTRING(r.RowKey, CHARINDEX(N'_', r.RowKey) + 1, 100)
              FROM cfg.RowDef AS r
             WHERE r.CalculationRole <> 0
               AND r.CalculationTarget IS NULL
               AND CHARINDEX(N'_', r.RowKey) > 1
               AND CHARINDEX(N'_', r.RowKey) < DATALENGTH(r.RowKey) / 2;
            UPDATE t
               SET t.ZeroInputMonthGivesZeroResults = 1
              FROM cfg.TableDef AS t
             WHERE t.ZeroInputMonthGivesZeroResults = 0
               AND EXISTS (SELECT 1 FROM cfg.ColumnDef AS c
                            WHERE c.TableDefId = t.Id AND c.IsMonthColumn = 1 AND c.MonthNumber IS NOT NULL);
            """;

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ZeroInputMonthGivesZeroResults",
                schema: "cfg",
                table: "TableDef")
                .Annotation("Relational:DefaultConstraintName", "DF_TableDef_ZeroMonth");

            migrationBuilder.DropColumn(
                name: "CalculationTarget",
                schema: "cfg",
                table: "RowDef");
        }
    }
}
