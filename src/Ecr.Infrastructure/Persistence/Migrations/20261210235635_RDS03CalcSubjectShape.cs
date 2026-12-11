using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Ecr.Infrastructure.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class RDS03CalcSubjectShape : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_ReportDatasetSource_Shape",
                schema: "cfg",
                table: "ReportDatasetSource");

            migrationBuilder.AddColumn<string>(
                name: "CalcSubjectCode",
                schema: "cfg",
                table: "ReportDatasetSource",
                type: "nvarchar(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReportDatasetSource_CalcSubject",
                schema: "cfg",
                table: "ReportDatasetSource",
                sql: "([Shape] = 3 AND [CalcSubjectCode] IS NOT NULL AND LEN([CalcSubjectCode]) > 0 AND [TemplateCode] = N'' AND [SheetCode] = N'' AND [TableCode] = N'') OR ([Shape] <> 3 AND [CalcSubjectCode] IS NULL)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReportDatasetSource_Shape",
                schema: "cfg",
                table: "ReportDatasetSource",
                sql: "[Shape] IN (0, 1, 2, 3)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_ReportDatasetSource_CalcSubject",
                schema: "cfg",
                table: "ReportDatasetSource");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReportDatasetSource_Shape",
                schema: "cfg",
                table: "ReportDatasetSource");

            migrationBuilder.DropColumn(
                name: "CalcSubjectCode",
                schema: "cfg",
                table: "ReportDatasetSource");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReportDatasetSource_Shape",
                schema: "cfg",
                table: "ReportDatasetSource",
                sql: "[Shape] IN (0, 1, 2)");
        }
    }
}
