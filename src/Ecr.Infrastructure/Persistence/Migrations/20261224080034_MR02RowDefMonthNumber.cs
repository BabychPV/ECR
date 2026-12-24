using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class MR02RowDefMonthNumber : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte>(
                name: "MonthNumber",
                schema: "cfg",
                table: "RowDef",
                type: "tinyint",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_RowDef_Month",
                schema: "cfg",
                table: "RowDef",
                sql: "MonthNumber BETWEEN 1 AND 12");

            migrationBuilder.Sql(RowMonthMigrationSql.TakeMonthsBack);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(RowMonthMigrationSql.KeepMonths);

            migrationBuilder.DropCheckConstraint(
                name: "CK_RowDef_Month",
                schema: "cfg",
                table: "RowDef");

            migrationBuilder.DropColumn(
                name: "MonthNumber",
                schema: "cfg",
                table: "RowDef");
        }
    }
}
