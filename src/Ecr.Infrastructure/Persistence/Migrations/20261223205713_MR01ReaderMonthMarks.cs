using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MR01ReaderMonthMarks : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ReadNumbersChangedAtUtc",
                schema: "calc",
                table: "CalculationRun",
                type: "datetime2(3)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReadNumbersChangedSheets",
                schema: "calc",
                table: "CalculationRun",
                type: "nvarchar(max)",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_CalculationRun_ReadNumbersChanged",
                schema: "calc",
                table: "CalculationRun",
                columns: new[] { "PeriodKey", "DocumentId" },
                filter: "[ReadNumbersChangedAtUtc] IS NOT NULL")
                .Annotation("SqlServer:Include", new[] { "ProjectId", "Status", "ReadNumbersChangedAtUtc" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_CalculationRun_ReadNumbersChanged",
                schema: "calc",
                table: "CalculationRun");

            migrationBuilder.DropColumn(
                name: "ReadNumbersChangedAtUtc",
                schema: "calc",
                table: "CalculationRun");

            migrationBuilder.DropColumn(
                name: "ReadNumbersChangedSheets",
                schema: "calc",
                table: "CalculationRun");
        }
    }
}
