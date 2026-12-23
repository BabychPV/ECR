using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RU01CalculationRunFullAsOf : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "FullAsOfUtc",
                schema: "calc",
                table: "CalculationRun",
                type: "datetime2(3)",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_FormulaDef_Table",
                schema: "cfg",
                table: "FormulaDef",
                column: "TableDefId")
                .Annotation("SqlServer:Include", new[] { "IsDeleted" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_FormulaDef_Table",
                schema: "cfg",
                table: "FormulaDef");

            migrationBuilder.DropColumn(
                name: "FullAsOfUtc",
                schema: "calc",
                table: "CalculationRun");
        }
    }
}
