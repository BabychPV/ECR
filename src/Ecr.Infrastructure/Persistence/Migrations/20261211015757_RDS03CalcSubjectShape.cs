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

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReportDatasetColumn_Kind",
                schema: "cfg",
                table: "ReportDatasetColumn");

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

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReportDatasetColumn_Kind",
                schema: "cfg",
                table: "ReportDatasetColumn",
                sql: "[Kind] BETWEEN 0 AND 5");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // Відкат без мовчазної втрати: джерела «Зовнішній розрахунок» (форма 3) і колонки «широке число» (5) старою схемою
            // не виражаються — спершу зупиняємось із поясненням, а не падаємо на CHECK після того, як колонку вже прибрано.
            migrationBuilder.Sql(
                "IF EXISTS (SELECT 1 FROM cfg.ReportDatasetSource WHERE Shape = 3) OR EXISTS (SELECT 1 FROM cfg.ReportDatasetColumn WHERE Kind = 5) "
                + "THROW 50435, N'RDS03CalcSubjectShape Down: report datasets use the External calculation source (Shape = 3) "
                + "or the WideNumber column type (Kind = 5); delete those dataset revisions before rolling back.', 1;");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReportDatasetSource_CalcSubject",
                schema: "cfg",
                table: "ReportDatasetSource");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReportDatasetSource_Shape",
                schema: "cfg",
                table: "ReportDatasetSource");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ReportDatasetColumn_Kind",
                schema: "cfg",
                table: "ReportDatasetColumn");

            migrationBuilder.DropColumn(
                name: "CalcSubjectCode",
                schema: "cfg",
                table: "ReportDatasetSource");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReportDatasetSource_Shape",
                schema: "cfg",
                table: "ReportDatasetSource",
                sql: "[Shape] IN (0, 1, 2)");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ReportDatasetColumn_Kind",
                schema: "cfg",
                table: "ReportDatasetColumn",
                sql: "[Kind] BETWEEN 0 AND 4");
        }
    }
}
