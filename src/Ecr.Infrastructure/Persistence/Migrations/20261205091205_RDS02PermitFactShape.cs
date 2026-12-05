using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RDS02PermitFactShape : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_ReportDatasetSource_Shape",
                schema: "cfg",
                table: "ReportDatasetSource");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReportDatasetSource_Shape",
                schema: "cfg",
                table: "ReportDatasetSource",
                sql: "[Shape] IN (0, 1, 2)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_ReportDatasetSource_Shape",
                schema: "cfg",
                table: "ReportDatasetSource");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReportDatasetSource_Shape",
                schema: "cfg",
                table: "ReportDatasetSource",
                sql: "[Shape] IN (0, 1)");
        }
    }
}
