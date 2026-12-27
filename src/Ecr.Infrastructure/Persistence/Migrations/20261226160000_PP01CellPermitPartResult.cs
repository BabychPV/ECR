using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>
    /// F200: whose result a part divides. Filled only for the parts of a number a methodology gives; NULL in the parts of a typed number and of a formula.
    /// </summary>
    /// <remarks>
    /// Nullable columns without a default: only the description of the table changes, no row is written. <c>arc.CellPermitPart</c> gets the same three
    /// in <c>12-archive-tables.sql</c>, before the archive procedure is made. The way back takes away the division of such numbers: the older build has
    /// no place for it and would show parts that belong to nothing. How many there are is printed before they go.
    /// </remarks>
    public partial class PP01CellPermitPartResult : Migration
    {
        private const string RemoveDivided = """
            EXEC sys.sp_executesql N'
            DECLARE @pp01Line nvarchar(400) = (SELECT CONCAT(N''PP01: parts of numbers of methodologies, removed by this step: '', COUNT(*),
                                                             N'', documents: '', COUNT(DISTINCT DocumentId)) FROM doc.CellPermitPart WHERE MethodologyId IS NOT NULL);
            PRINT @pp01Line;
            DELETE FROM doc.CellPermitPart WHERE MethodologyId IS NOT NULL;';
            """;

        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "MethodologyId",
                schema: "doc",
                table: "CellPermitPart",
                type: "int",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OutputCode",
                schema: "doc",
                table: "CellPermitPart",
                type: "nvarchar(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SubstanceEntryId",
                schema: "doc",
                table: "CellPermitPart",
                type: "int",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RemoveDivided);

            migrationBuilder.DropColumn(name: "MethodologyId", schema: "doc", table: "CellPermitPart");
            migrationBuilder.DropColumn(name: "OutputCode", schema: "doc", table: "CellPermitPart");
            migrationBuilder.DropColumn(name: "SubstanceEntryId", schema: "doc", table: "CellPermitPart");
        }
    }
}
