using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <summary>The formula of a row by its row: rpt.fn_TotalRows asks it for the cells of a report. No data changes.</summary>
    public partial class FD01FormulaRowIndex : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateIndex(
                name: "IX_FormulaDef_Row",
                schema: "cfg",
                table: "FormulaDef",
                column: "RowDefId",
                filter: "[RowDefId] IS NOT NULL")
                .Annotation("SqlServer:Include", new[] { "TableDefId", "IsDeleted" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_FormulaDef_Row",
                schema: "cfg",
                table: "FormulaDef");
        }
    }
}
